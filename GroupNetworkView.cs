using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using static Orbit.Visuals;

namespace Orbit;

internal sealed partial class GroupNetworkWindow
{
    readonly StackPanel meshBody = new();
    readonly ScrollViewer meshScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false };
    readonly TextBlock meshAlert = MeshText("", 14);
    readonly TextBlock meshSubhead = MeshText("Готовим сеть…", 14, Text, true);
    readonly TextBlock meshTime = MeshText("", 14, Text, true);
    readonly TextBlock meshMeter = MeshText("", 13, Muted);
    readonly Border meshLight = Panel(Muted, 4);
    Button meshCoordination = null!;
    TextBox? meshCodeField;
    Func<bool>? meshFormEdited;
    GroupStatus? drawn;
    string meshPage = "home", drawnPage = "", lastIssue = "";

    static TextBlock MeshText(string text, double size = 15, Brush? ink = null, bool bold = false)
    {
        var label = Label(text, size, ink, bold);
        label.TextWrapping = TextWrapping.Wrap;
        label.Margin = new Thickness(0, 0, 0, 7);
        return label;
    }

    // Keep references to the live palette brushes so open windows follow the theme.
    static Brush MeshBackground => Chrome(ThemeTone.Window, "#FF131726");
    static Brush MeshRule => Chrome(ThemeTone.Edge, "#326E83A8");
    static Brush MeshControl => Chrome(ThemeTone.Control, "#FF30374D");

    static Border MeshEmblem(string symbol, double size = 46, bool active = true)
    {
        var badge = Panel(active ? OrbitPalette.Accent : Chrome(ThemeTone.Control, "#C4333F57"), size * .33);
        badge.Width = badge.Height = size;
        badge.VerticalAlignment = VerticalAlignment.Center;
        badge.Margin = new Thickness(0, 0, 13, 0);
        badge.Child = Glyph(symbol, Math.Round(size * .44), active ? Dark : Muted);
        return badge;
    }

    static Button MeshButton(string title, Action? run, bool main = false, bool danger = false)
    {
        var ink = main ? Dark : danger ? Chrome(ThemeTone.Danger, "#FFFFB8BE") : Text;
        var button = Button(Label(title, 13.5, ink, true), run,
            main ? OrbitPalette.Accent : danger ? Chrome(ThemeTone.Danger, "#13FD8892") : MeshControl,
            new Thickness(14, 8, 14, 8));
        if (!main) button.BorderBrush = danger ? Chrome(ThemeTone.Danger, "#28FFA0AD") : MeshRule;
        button.Margin = new Thickness(0, 4, 8, 3);
        button.MinHeight = 39;
        System.Windows.Automation.AutomationProperties.SetName(button, title);
        return button;
    }

    static WrapPanel MeshRow(params UIElement[] elements)
    {
        var row = new WrapPanel();
        foreach (var e in elements) row.Children.Add(e);
        return row;
    }

    static StackPanel MeshStack(params UIElement[] elements)
    {
        var stack = new StackPanel();
        foreach (var e in elements) stack.Children.Add(e);
        return stack;
    }

    static Border MeshTile(bool highlight, params UIElement[] elements)
    {
        var surface = Panel(OrbitGlass.Surface(highlight),23, new Thickness(20, 18, 16, 15), OrbitGlass.Rim());
        surface.Margin = new Thickness(0, 0, 0, 12);
        surface.Child = MeshStack(elements);
        return surface;
    }

    static Button MeshModeButton(string symbol, string title, string detail, Action choose, bool selected)
    {
        var ink = selected ? Dark : Text;
        var icon = Glyph(selected ? "\uE73E" : symbol, 16, selected ? Dark : OrbitPalette.Accent);
        icon.Margin = new Thickness(0, 0, 9, 0);
        var caption = MeshText(title, 14, ink, true);
        caption.Margin = default;
        var row = new DockPanel { Children = { icon, caption } };
        var button = Button(row, choose, selected ? OrbitPalette.Accent : MeshControl, new Thickness(12, 10, 12, 10));
        if (!selected) button.BorderBrush = MeshRule;
        button.MinHeight = 43;
        button.ToolTip = detail;
        ToolTipService.SetShowOnDisabled(button, true);
        System.Windows.Automation.AutomationProperties.SetName(button, title);
        System.Windows.Automation.AutomationProperties.SetHelpText(button, detail);
        if (selected) System.Windows.Automation.AutomationProperties.SetItemStatus(button, "Выбрано");
        return button;
    }

    // Approval applies to a single participant. The dashboard reuses these
    // choices to switch the local adapter without changing any permissions.
    static Grid MeshModes(Action orbit, Action vpn, string vpnHint, bool? vpnSelected = null, bool vpnEnabled = true)
    {
        var choices = new Grid { Margin = new Thickness(0, 6, 0, 8), MaxWidth = 382, HorizontalAlignment = HorizontalAlignment.Left };
        choices.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        choices.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        choices.ColumnDefinitions.Add(new ColumnDefinition());
        choices.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var first = MeshModeButton("\uE8BD", "Orbit Network", "Сообщения и звонки без VPN и доступа к сетевым службам ПК.", orbit, vpnSelected == false);
        var second = MeshModeButton("\uE968", "Полноценный VPN", vpnHint, vpn, vpnSelected == true);
        second.IsEnabled = vpnEnabled;
        choices.Children.Add(first);
        choices.Children.Add(second);
        // Keep both labels whole when the vertical scrollbar takes space.
        void ArrangeModes(bool wide)
        {
            Grid.SetRow(second, wide ? 0 : 1);
            Grid.SetColumn(second, wide ? 1 : 0);
            second.Margin = wide ? new Thickness(8, 0, 0, 0) : new Thickness(0, 6, 0, 0);
        }
        ArrangeModes(false);
        var available = new Grid { Children = { choices } };
        available.SizeChanged += (_, e) =>
        {
            bool wide = e.NewSize.Width >= 330;
            if (e.WidthChanged && wide != (Grid.GetColumn(second) == 1)) ArrangeModes(wide);
        };
        return available;
    }

    Border MeshMember(GroupMember item, string status, WrapPanel actions, bool online)
    {
        var name = MeshText(item.Name + (item.Founder ? "   ·   Администратор" : ""), 16, Text, true);
        name.Margin = new Thickness(0, 0, 0, 2);
        var details = MeshText(item.Active ? $"{item.Address}   ·   {status}" : status, 13, Muted);
        details.Margin = default;
        var identity = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        var avatar=Panel(MeshControl,16,stroke:MeshRule);
        avatar.Width=avatar.Height=44;
        var trimmed=item.Name.Trim();
        var initial=trimmed.Length==0 ? "?" : System.Globalization.StringInfo.GetNextTextElement(trimmed).ToUpperInvariant();
        var letter=Label(initial,18,item.Linked && !item.Recovering ? OrbitPalette.Accent : Muted,true);
        letter.HorizontalAlignment=HorizontalAlignment.Center;
        avatar.Child=letter;
        if (item.Approved) ChatAvatars.Bind(avatar, "net:" + item.ID, AvatarAlias(item));
        var dot=Panel(item.Linked && !item.Recovering ? OrbitPalette.Accent : Muted,7,stroke:MeshBackground);
        dot.Width=dot.Height=13;
        dot.BorderThickness=new Thickness(2);
        dot.HorizontalAlignment=HorizontalAlignment.Right;
        dot.VerticalAlignment=VerticalAlignment.Bottom;
        dot.Margin=new Thickness(0,0,-1,-1);
        identity.Children.Add(new Grid { Margin=new Thickness(0,0,13,0),VerticalAlignment=VerticalAlignment.Center,
            Children={avatar,dot} });
        var heading = new WrapPanel { Children={ name } };
        if (online && !item.Recovering)
        {
            var badge = Panel(MeshControl,10,new Thickness(9,3,9,3));
            badge.Margin = new Thickness(6,0,0,2);
            badge.VerticalAlignment = VerticalAlignment.Center;
            badge.Child = Label(item.Active ? "VPN" : "Orbit Network",12,OrbitPalette.Accent,true);
            badge.ToolTip = item.Active ? "Подключение по IP" : "Чат и звонки без VPN";
            heading.Children.Add(badge);
        }
        identity.Children.Add(MeshStack(heading, details));
        var card = MeshTile(false, MeshActionLine(identity, actions, 724));
        card.Padding = new Thickness(16, 12, 8, 12);
        card.Margin = new Thickness(0, 0, 0, 8);
        return card;
    }

    static Grid MeshActionLine(UIElement identity, WrapPanel actions, double breakpoint)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.Children.Add(identity);
        row.Children.Add(actions);
        actions.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetRow(actions, 1);
        actions.Margin = new Thickness(0, 9, 0, 0);
        row.SizeChanged += (_, e) =>
        {
            bool wide = e.NewSize.Width >= breakpoint;
            if (!e.WidthChanged || wide == (Grid.GetColumn(actions) == 1)) return;
            Grid.SetRow(actions, wide ? 0 : 1);
            Grid.SetColumn(actions, wide ? 1 : 0);
            actions.MaxWidth = wide ? 475 : double.PositiveInfinity;
            actions.Margin = wide ? new Thickness(12, 0, 0, 0) : new Thickness(0, 9, 0, 0);
        };
        return row;
    }

    void BuildMeshWindow()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Background = System.Windows.Media.Brushes.Transparent;
        Foreground = Text;
        UseLayoutRounding = true;
        Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        var layout = networkMain;
        networkSurface.Children.Add(layout);
        Content = networkSurface;

        meshLight.Width = meshLight.Height = 8;
        meshLight.Margin = new Thickness(2, 0, 9, 0);
        meshSubhead.Margin = default;
        var status = Panel(MeshControl,15,new Thickness(11,7,13,7));
        status.VerticalAlignment = VerticalAlignment.Center;
        status.HorizontalAlignment = HorizontalAlignment.Left;
        status.Child = new DockPanel { Children = { meshLight, meshSubhead } };
        meshCoordination = MeshButton("Координация", () => OpenNetworkCoordination());
        meshCoordination.IsEnabled = false;
        meshCoordination.ToolTip = "Сервер HTTPS и Telegram для чатов и сетей Orbit";
        var stop = MeshButton("Отключиться", () =>
        {
            if (!mesh.Members.Any(m => m.Linked) ||
                MeshAsk("Отключиться от всех участников этой сети? Чтобы продолжить общение без VPN, выберите «Orbit Network»."))
            {
                Host.UpdateSlot(slot=>slot with {Offline=true});
                Close();
            }
        }, danger: true);
        stop.ToolTip = "Завершить все соединения этой сети. Профиль сохранится.";
        meshStop=stop;
        profilePicker=MeshButton("Мои сети  ⌄",ChooseNetwork);
        profilePicker.Visibility=Visibility.Collapsed;
        var actions = MeshRow(profilePicker,meshCoordination, stop);
        var head = MeshActionLine(status, actions, 640);
        head.Margin = new Thickness(0, 4, 0, 11);
        DockPanel.SetDock(head, Dock.Top);
        layout.Children.Add(head);
        meshAlert.Visibility = Visibility.Collapsed;
        meshAlert.Padding = new Thickness(12, 8, 12, 8);
        meshAlert.Background = Chrome(ThemeTone.Inset, "#7D1B2740");
        DockPanel.SetDock(meshAlert, Dock.Top);
        layout.Children.Add(meshAlert);
        meshBody.Margin = new Thickness(0, 0, 6, 0);
        meshScroll.Content = meshBody;
        layout.Children.Add(meshScroll);
        meshBody.Children.Add(MeshTile(false, MeshText("Открываем локальный профиль…")));
    }

    void MeshNotice(string message)
    {
        meshAlert.Text = message;
        meshAlert.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void MeshUnavailable(string message)
    {
        meshCodeField = null;
        meshFormEdited = null;
        meshSubhead.Text = "Модуль недоступен";
        meshStop.Visibility = Visibility.Visible;
        meshLight.Background = Muted;
        meshCoordination.IsEnabled = false;
        meshBody.Children.Clear();
        meshBody.Children.Add(MeshTile(false, MeshText(message)));
        MeshNotice("");
    }

    void MeshPage(string page)
    {
        meshPage = page;
        drawnPage = "";
        MeshNotice(mesh.Error);
        DrawMesh();
        meshScroll.ScrollToHome();
    }

    internal void PrepareInvitation()
    {
        ShowNetworkMain();
        if (manualBusy || mesh.Pending != null || mesh.Joining || joining!=null) return;
        if (meshFormEdited?.Invoke() == true || !string.IsNullOrWhiteSpace(meshCodeField?.Text))
        {
            MeshNotice("Сохраните изменения или вернитесь назад перед созданием приглашения.");
            return;
        }
        if (mesh.Established && !mesh.Admin)
        {
            MeshPage("home");
            MeshNotice("Добавлять участников может только администратор сети.");
            return;
        }
        MeshPage(mesh.Established ? "invite" : "create");
    }

    // Untrusted routing hints only. Transport verifies the entire signed card.
    static (string Room,string Target,bool Internet,string Sender)? ReadInvite(string code)
    {
        if (OrbitJoinCode.Parse(code) is not { Network:true, Answer:false } parsed) return null;
        try
        {
            string value = parsed.Value[4..].Replace('-','+').Replace('_','/');
            var raw = Convert.FromBase64String(value.PadRight((value.Length+3)/4*4,'='));
            using var card = System.Text.Json.JsonDocument.Parse(raw);
            if (card.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            string room="",target="",sender="";
            bool internet=false,hasCode=false;
            foreach (var field in card.RootElement.EnumerateObject())
            {
                if (field.Name.Equals("Code",StringComparison.OrdinalIgnoreCase)) hasCode=true;
                if (field.Name.Equals("Sender",StringComparison.OrdinalIgnoreCase) && field.Value.ValueKind==System.Text.Json.JsonValueKind.Object)
                    foreach (var part in field.Value.EnumerateObject())
                        if (part.Name.Equals("ID",StringComparison.OrdinalIgnoreCase) && part.Value.ValueKind==System.Text.Json.JsonValueKind.String)
                            sender=part.Value.GetString()??"";
                if (field.Name.Equals("Extended",StringComparison.OrdinalIgnoreCase))
                    internet=field.Value.ValueKind==System.Text.Json.JsonValueKind.True;
                if (field.Value.ValueKind!=System.Text.Json.JsonValueKind.String) continue;
                if (field.Name.Equals("Room",StringComparison.OrdinalIgnoreCase)) room=field.Value.GetString()??"";
                if (field.Name.Equals("Target",StringComparison.OrdinalIgnoreCase)) target=field.Value.GetString()??"";
            }
            return hasCode ? (room,target,internet,sender) : null;
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException) { return null; }
    }

    // The common code picker can only populate the current manual form. The
    // user still chooses whether to reply or establish a direct connection.
    internal string? FillMeshCode(string code, bool answer)
    {
        if (meshClosed || !meshLoaded) return "Дождитесь открытия сети Orbit.";
        if (mesh.Revoked) return "Доступ у этого профиля отозван. Для нового приглашения откройте «Мои сети → Создать или добавить сеть».";
        ShowNetworkMain();
        if (manualBusy || joining!=null) return "Дождитесь завершения текущего действия.";
        code = code.Trim();
        if (code.Length is < 5 or > 28000 || !code.StartsWith(answer ? "GA3." : "OG3.", StringComparison.Ordinal))
            return "Проверьте код сети Orbit.";
        if (answer)
        {
            if (mesh.Pending is not { Stage: "offer" } offer || drawn?.Pending?.Ticket != offer.Ticket ||
                offer.Bridged || IsReturning(offer.Ticket) || coordinator?.VisitTicket(offer.Ticket) == true)
                return "Ответ можно ввести, пока открыто ваше приглашение для ручного обмена.";
        }
        else
        {
            if (mesh.Pending != null || mesh.Joining || coordinator?.Visiting == true)
                return "Сначала завершите или отмените текущее подключение.";
            if (meshFormEdited?.Invoke() == true)
                return "В открытой форме есть изменения. Сохраните их или вернитесь назад перед вводом приглашения.";
            if (meshPage != "join") MeshPage("join");
        }

        if (meshCodeField is not { } field) return "Поле для кода сейчас недоступно.";
        string entered = field.Text.Trim();
        if (entered.Length != 0 && entered != code)
            return "В поле уже введён другой код. Очистите его перед заменой.";
        if (entered.Length == 0) field.Text = code;
        field.BringIntoView();
        return null;
    }

    static TextBlock MeshCodeHelp() =>
        MeshText("После сверки каждый выбирает доступ. По умолчанию VPN выключен.", 13, Muted);

    // Ignore traffic, transient coordination payloads and the countdown when
    // comparing the layout. A poll must never interrupt typing or focus.
    static bool SameMeshPage(GroupStatus a, GroupStatus b, string page)
    {
        if (a.Room != b.Room || a.Stun != b.Stun || a.Self != b.Self || a.Alias != b.Alias || a.Share != b.Share ||
            a.OwnerID != b.OwnerID || a.Managed != b.Managed || a.NeedsApproval != b.NeedsApproval ||
            a.Revoked != b.Revoked || a.CanInvite != b.CanInvite || !a.Forgotten.SequenceEqual(b.Forgotten) ||
            a.Name != b.Name || a.Joining != b.Joining || a.Founder != b.Founder || a.Address != b.Address) return false;
        var p = a.Pending;
        var q = b.Pending;
        if (p != q && (p == null || q == null || p with { Seconds = 0 } != q with { Seconds = 0 })) return false;
        if (p != null || page != "home") return true;
        if (a.Active != b.Active || a.Ready != b.Ready || a.Starting != b.Starting ||
            a.Members.Length != b.Members.Length || !a.Hints.SequenceEqual(b.Hints) ||
            !a.Offers.SequenceEqual(b.Offers) || a.DirectoryReady != b.DirectoryReady ||
            !a.Directory.SequenceEqual(b.Directory)) return false;
        for (int i = 0; i < a.Members.Length; i++)
        {
            var m = a.Members[i];
            var n = b.Members[i];
            if (m.ID != n.ID || m.CanRevoke != n.CanRevoke || m.Approved != n.Approved || m.Name != n.Name || m.Founder != n.Founder || m.Ticket != n.Ticket ||
                m.Linked != n.Linked || m.Phase != n.Phase || m.Remote != n.Remote || m.Allowed!=n.Allowed || m.Address != n.Address || m.Active != n.Active ||
                m.CanRequestVPN != n.CanRequestVPN || m.VPNRequest != n.VPNRequest || m.VPNRequested != n.VPNRequested ||
                m.VPNReply != n.VPNReply) return false;
        }
        return true;
    }

    Button meshStop=null!;
    string drawnCoordination="";
    void DrawMesh()
    {
        var s = mesh;
        if (lastIssue != s.Error || meshAlert.Text.StartsWith("Нет ответа", StringComparison.Ordinal))
            MeshNotice(lastIssue = s.Error);
        var pending = s.Pending;
        meshStop.Visibility = s.Established || Failed ? Visibility.Visible : Visibility.Collapsed;
        profilePicker.Visibility = s.Established || Host.NetworkPreferences.Networks.Count>0 ? Visibility.Visible : Visibility.Collapsed;
        meshCoordination.IsEnabled = !s.Revoked && joining==null && (!s.Joining || coordinator?.Visiting==true);
        int linked = s.Members.Count(m => m.Linked && !m.Recovering);
        meshLight.Background = linked > 0 ? OrbitPalette.Accent : Muted;
        meshSubhead.Text = s.Revoked ? "Доступ отозван" : s.NeedsApproval ? "Ожидает подтверждения" : s.Starting ? "Включаем VPN…" :
            s.Established ? linked!=0 ? $"Прямых подключений   ·   {linked}" :
                s.Members.Any(m=>m.Recovering) ? "Восстанавливаем связь…" : "Нет прямых подключений" : "Сети Orbit";
        if (pending != null) meshTime.Text = pending.Seconds > 0 ?
            $"Код действует ещё {pending.Seconds / 60}:{pending.Seconds % 60:00}" : "Ожидаем соединения…";
        // A server retry can start while the user is editing the network.
        // Keep the draft and keyboard focus until they return to the dashboard.
        if (pending?.Coordinated==true && drawn?.Pending==null && drawn?.Room==s.Room &&
            drawnPage==meshPage && meshPage!="home" && !s.Revoked) return;
        ulong tx = 0, rx = 0;
        foreach (var m in s.Members) { tx += m.Tx; rx += m.Rx; }
        meshMeter.Text = $"Передано {MeshBytes(tx)}   ·   Получено {MeshBytes(rx)}";
        string coordination = meshPage=="home" && coordinator!=null && s.Established ?
            (SharedServer!="" ? "server/" : "")+(coordinator.Connected ? "on" : coordinator.BotSummary) + string.Concat(s.Members.Select(m=>
                HasBindingRequest(m) ? 'r' : coordinator.Peer(m.ID) is {} peer ? peer.Paused ? 'p' : 'a' : coordinator.Waiting(m.ID) ? 'w' : '-')) : "";
        if (drawn != null && drawnPage == meshPage && SameMeshPage(drawn, s, meshPage) &&
            (pending!=null || drawnCoordination==coordination)) return;
        drawnCoordination=coordination;

        if (drawn?.Pending?.Ticket != pending?.Ticket || drawn?.Pending?.Stage != pending?.Stage ||
            drawn?.Room != s.Room)
        {
            meshPage = "home";
            MeshNotice(lastIssue = s.Error);
            meshScroll.ScrollToHome();
        }
        drawn = s;
        drawnPage = meshPage;
        meshCodeField = null;
        meshFormEdited = null;
        meshChatButtons.Clear();
        // A text block retained between polls cannot have two visual parents.
        foreach (var field in new[] { meshTime, meshMeter })
            if (field.Parent is StackPanel old) old.Children.Remove(field);
        meshBody.Children.Clear();
        if (s.Revoked)
        {
            ShowRevocation(s);
            return;
        }
        if (coordinator?.Invitation is { } invite)
            meshBody.Children.Add(MeshTile(true,MeshText(invite,18,Text,true),MeshRow(
                MeshButton("Посмотреть",()=>TelegramSettings(),true),
                MeshButton("Отклонить",async ()=>await Coordinator.DeclineVisit()))));
        if (pending != null) MeshInvitation(pending);
        else if (meshPage=="request") RequestForm();
        else if (meshPage is "join" or "create" or "settings" or "invite") MeshForm();
        else
        {
            if (s.Established) MeshDashboard();
            else
            {
                ShowDirectory();
                if (joining==null) MeshWelcome();
            }
        }
    }

    static string MeshBytes(ulong n) => n switch
    {
        >= 1073741824 => $"{n / 1073741824d:N1} ГБ",
        >= 1048576 => $"{n / 1048576d:N1} МБ",
        >= 1024 => $"{n / 1024d:N0} КБ",
        _ => $"{n} Б"
    };

    internal bool ShowsConnectButton { get; private set; }

    void MeshWelcome()
    {
        var connect = MeshButton("Подключить друга", Host.Present, true);
        var caption = Label("", 14, Dark, true);
        connect.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { Glyph("\uE8FA", 16, Dark), caption }
        };
        void UpdateButton()
        {
            var title = Host.State.Verified ? "Открыть беседу" : "Подключить друга";
            caption.Text = "  " + title;
            System.Windows.Automation.AutomationProperties.SetName(connect, title);
            connect.ToolTip = Host.State.Verified ? "Вернуться к собеседнику" : "Обменяйтесь кодами и сверьте их с другом. VPN не нужен.";
        }
        UpdateButton();
        connect.IsVisibleChanged += (_, _) =>
        {
            ShowsConnectButton = connect.IsVisible;
            if (ShowsConnectButton) { UpdateButton(); Host.Changed += UpdateButton; }
            else Host.Changed -= UpdateButton;
            Host.DrawTabs();
        };
        var welcome = MeshTile(false,
            MeshText("ЧАТ И ЗВОНКИ", 12, OrbitPalette.Accent, true),
            MeshText("Orbit Network", 22, Text, true),
            MeshText("Друг появится в «Чатах». Можно позвонить, показать экран и отправить файлы.", 14, Muted),
            MeshRow(connect),
            new Border { Background = MeshRule, Height = 1, Margin = new Thickness(0, 17, 0, 17) },
            MeshText("ИГРЫ И ПРИЛОЖЕНИЯ", 12, OrbitPalette.Accent, true),
            MeshText("Общая сеть", 21, Text, true),
            MeshText("Создайте сеть или вступите в сеть друга. Для игр и других программ выберите «Полноценный VPN». Каждый сам решает, кому дать доступ.", 14, Muted),
            MeshRow(MeshButton("Создать сеть", () => MeshPage("create")),
                MeshButton("Войти по коду", () => MeshPage("join"))));
        meshBody.Children.Add(NetworkIntro(welcome));
    }

    // Keep the illustration independent of the caller's device list and IPs.
    // Use palette brushes directly so a theme change also recolours the links.
    static Grid NetworkIntro(Border card)
    {
        var scene = new Grid { Margin = new Thickness(0,12,0,12), MaxWidth = 1050 };
        scene.ColumnDefinitions.Add(new ColumnDefinition());
        scene.ColumnDefinitions.Add(new ColumnDefinition());
        var map = new Canvas { Width = 336, Height = 182, ClipToBounds = true };
        var picture = new Viewbox { Child = map, Height = 187, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,0,0,12) };
        void Place(FrameworkElement element,double x,double y)
        {
            Canvas.SetLeft(element,x-element.Width/2);
            Canvas.SetTop(element,y-element.Height/2);
            map.Children.Add(element);
        }
        for (int i=0;i<3;i++)
        {
            double width=150+i*69;
            Place(new System.Windows.Shapes.Ellipse { Width=width,Height=73+i*25,
                Stroke=OrbitPalette.Accent,StrokeThickness=1,Opacity=.38-i*.09,
                RenderTransformOrigin=new Point(.5,.5),RenderTransform=new RotateTransform(-17) },168,91);
        }
        foreach (var (x,y,icon) in new[] { (48,124,"\uE7F4"),(253,40,"\uE770"),(294,111,"\uE7F8") })
        {
            map.Children.Add(new System.Windows.Shapes.Line { X1=166,Y1=89,X2=x,Y2=y,
                Stroke=OrbitPalette.Accent,Opacity=.6,StrokeThickness=1.5,StrokeDashArray=new DoubleCollection{3,4} });
            var unit=Panel(Chrome(ThemeTone.Control,"#FF30405D"),17,stroke:MeshRule);
            unit.Width=unit.Height=48;
            unit.Child=Glyph(icon,20,Text);
            Place(unit,x,y);
        }
        foreach (int d in new[]{125,99,79})
            Place(new System.Windows.Shapes.Ellipse { Width=d,Height=d,Fill=OrbitPalette.Accent,Opacity=.085 },166,89);
        var hub=Panel(OrbitPalette.Accent,34);
        hub.Width=hub.Height=68;
        hub.Child=Glyph("\uE968",29,Dark);
        Place(hub,166,89);
        var heading=MeshText("Сеть для своих",32,Text,true);
        var copy=MeshText("Для общения достаточно Orbit. Включите VPN, чтобы играть вместе по локальной сети из разных городов.",15,Muted);
        copy.LineHeight=22;
        var intro=MeshStack(picture,heading,copy);
        intro.VerticalAlignment=VerticalAlignment.Center;
        intro.Margin=new Thickness(10,0,38,10);
        card.VerticalAlignment=VerticalAlignment.Center;
        card.Padding=new Thickness(23,21,19,18);
        scene.Children.Add(intro);
        scene.Children.Add(card);
        Grid.SetColumn(card,1);
        void Fit(bool wide)
        {
            intro.Visibility=wide ? Visibility.Visible : Visibility.Collapsed;
            scene.ColumnDefinitions[0].Width=new GridLength(wide ? .83 : 0,GridUnitType.Star);
            scene.MinHeight=wide ? 410 : 0;
        }
        Fit(false);
        scene.SizeChanged+=(_,e)=>{ if(e.WidthChanged) Fit(e.NewSize.Width>=800); };
        return scene;
    }

    readonly System.Collections.Generic.Dictionary<string,Button> meshChatButtons = new();

    Button MeshChatButton(string member)
    {
        var button = MeshButton("Чат", () => OpenNetworkText(member));
        meshChatButtons[member] = button;
        RefreshChatLabel(member);
        return button;
    }

    void RefreshChatLabel(string member)
    {
        if (!meshChatButtons.TryGetValue(member,out var button) || button.Content is not TextBlock label) return;
        int n = coordinator?.UnreadText(member) ?? 0;
        var title = n>0 ? $"Чат  ·  {n}" : "Чат";
        if (label.Text==title) return;
        label.Text=title;
        label.Foreground = n > 0 ? Dark : Text;
        button.Background = n > 0 ? OrbitPalette.Accent : ButtonSurface(MeshControl);
        System.Windows.Automation.AutomationProperties.SetName(button,title);
    }

    // Keep the network identity and adapter mode side by side on desktop.
    // Reflow the existing controls on resize without losing keyboard focus.
    static Grid MeshOverview(FrameworkElement overview,FrameworkElement access)
    {
        var grid=new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.RowDefinitions.Add(new RowDefinition {Height=GridLength.Auto});
        grid.RowDefinitions.Add(new RowDefinition {Height=GridLength.Auto});
        overview.VerticalAlignment=VerticalAlignment.Center;
        grid.Children.Add(overview);
        grid.Children.Add(access);
        void Fit(bool wide)
        {
            grid.ColumnDefinitions[1].Width=new GridLength(wide ? 1 : 0,GridUnitType.Star);
            Grid.SetColumn(access,wide ? 1 : 0);
            Grid.SetRow(access,wide ? 0 : 1);
            access.Margin=wide ? new Thickness(12,0,0,0) : new Thickness(0,12,0,0);
        }
        Fit(false);
        grid.SizeChanged+=(_,e)=>
        {
            bool wide=e.NewSize.Width>=808;
            if (e.WidthChanged && wide!=(Grid.GetColumn(access)==1)) Fit(wide);
        };
        return grid;
    }

    void MeshDashboard()
    {
        var s = mesh;
        var info = NetworkHeading(s);
        var settings = MeshButton("Настройки сети", () => MeshPage("settings"));
        var hint = s.Starting ? "Ожидаем разрешения Windows. Выберите «Orbit Network», чтобы отменить включение VPN." :
            s.Active ? $"Участников с доступом по IP   ·   {s.Members.Count(m => m.Active)}. Переход на «Orbit Network» сохранит разговоры." :
            s.Ready ? "Для игр и других программ включите VPN на обоих устройствах. Windows может запросить разрешение." :
            s.Members.Any(m => m.Linked) ? "Для VPN разрешите сетевой доступ нужному участнику ниже. Каждый включает VPN у себя." :
            "Чаты и звонки работают без VPN. Для игр разрешите доступ на обоих ПК.";
        var modes = MeshModes(
            () => { if (s.Active || s.Starting) ManualMesh("stop"); },
            () => { if (!s.Active && !s.Starting && s.Ready) ManualMesh("start"); },
            hint, s.Active || s.Starting, !s.Starting && (s.Active || s.Ready));
        var route=MeshText(s.Stun!="" ? "Через интернет" : "Локальная сеть",13,Text,true);
        route.Margin=default;
        var icon=Glyph(s.Stun!="" ? "\uE774" : "\uE839",15,OrbitPalette.Accent);
        icon.Margin=new Thickness(0,0,7,0);
        var routeLine=new DockPanel {VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,17,0),
            Children={icon,route}};
        var controls=MeshRow(settings,routeLine);
        controls.Margin=new Thickness(0,10,0,0);
        var summary=MeshStack(info,controls);
        var title=MeshText("Доступ к этому ПК",14,Text,true);
        title.Margin=default;
        var note=MeshText(hint,13,Muted);
        note.Margin=default;
        note.LineHeight=18;
        var access=Panel(Chrome(ThemeTone.Inset,"#7D152031"),17,new Thickness(16,12,16,14),MeshRule);
        access.Child=MeshStack(title,modes,note);
        var board=MeshStack(MeshOverview(summary,access));
        if (s.Active)
        {
            var address = MeshText(s.Address, 18, Text, true);
            address.FontFamily = new FontFamily("Cascadia Mono, Consolas");
            var hostTile = MeshStack(MeshText("Ваш IP в сети", 12, Muted), address);
            hostTile.Margin = new Thickness(0, 0, 15, 0);
            board.Children.Add(new Border { Background=MeshRule, Height=1, Margin=new Thickness(0,14,0,12) });
            board.Children.Add(MeshRow(hostTile, MeshButton("Копировать IP", () => CopyMesh(s.Address))));
            board.Children.Add(meshMeter);
        }
        meshBody.Children.Add(MeshTile(true, board));
        MembershipPanel(s);
    }

    bool MeshAsk(string text) => MessageBox.Show(Host, text, "Сеть Orbit",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    static TextBox MeshField(StackPanel stack, string name, string hint, string initial = "", bool code = false)
    {
        stack.Children.Add(MeshText(name, 13, Text, true));
        var input = Input(out var field, hint, OrbitPalette.Accent, initial);
        if (code) field.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        field.MaxLength = code ? 30001 : 30;
        if (code) field.AcceptsReturn = true;
        field.IsUndoEnabled = !code;
        System.Windows.Automation.AutomationProperties.SetName(field, name);
        input.Margin = new Thickness(0, 0, 0, 12);
        stack.Children.Add(input);
        return field;
    }

    void MeshForm()
    {
        var s = mesh;
        bool create = meshPage == "create", settings = meshPage == "settings", offer = meshPage == "invite";
        var form = MeshStack(MeshText(create ? "Создать сеть" : settings ? "Настройки сети" : offer ? "Пригласить в сеть" :
            "Принять приглашение", 22, Text, true));
        var name = create ? MeshField(form, "Название сети", "Например, Свои") : null;
        var alias = !s.Established || settings ? MeshField(form, "Ваше имя в сети", "Как вас увидят другие", s.Alias) : null;
        var share = NeighbourVisibility(s.Share);
        if (alias != null) form.Children.Add(share);
        var publish=new CheckBox { Content=MeshText("Показать название сети друзьям онлайн",14),IsChecked=true,
            Foreground=Text, Margin=new Thickness(0,2,0,3) };
        if (create)
        {
            form.Children.Add(publish);
            form.Children.Add(MeshText("Вы станете администратором. Только вы сможете приглашать и исключать участников. Друзья смогут общаться без вас.",13,Muted));
        }
        bool internet = s.Stun != "";
        var lan = MeshButton("Локальная сеть", null);
        var wan = MeshButton("Через интернет", null);
        form.Children.Add(MeshText("Где находятся устройства?", 14, Text, true));
        form.Children.Add(MeshRow(lan,wan));
        var stunBox = MeshStack();
        var stunField = MeshField(stunBox, "Служба STUN", "stun:имя:порт", s.Stun);
        stunField.MaxLength = 271;
        string Route() => internet ? stunField.Text.Trim() : "";
        meshFormEdited = () => name?.Text.Length > 0 || alias != null && alias.Text != s.Alias ||
            share.IsChecked != s.Share || Route() != s.Stun;
        stunBox.Children.Add(MeshText("Для разных роутеров. Служба STUN увидит ваш IP и UDP-порт. Адреса подключения получит и друг.", 14, Muted));
        form.Children.Add(stunBox);
        var localHint = MeshText("Для одного Wi-Fi, локальной сети или VPN. Адреса подключения получит только друг.",14,Muted);
        form.Children.Add(localHint);
        if (settings)
        {
            form.Children.Add(ReturnSettings());
            form.Children.Add(RoutePicker());
            form.Children.Add(MeshRow(MeshButton("Аккаунт MCP…", Host.OpenMcpAccount)));
        }
        else
        {
            var extra=MeshStack();
            extra.Visibility=Visibility.Collapsed;
            var choose=MeshButton("Выбрать сетевой адаптер…",()=>
            {
                if (extra.Children.Count==0) extra.Children.Add(RoutePicker());
                extra.Visibility=extra.Visibility==Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            });
            choose.HorizontalAlignment=HorizontalAlignment.Left;
            form.Children.Add(choose);
            form.Children.Add(extra);
        }
        var invite = create || settings || offer ? null : MeshField(form, "Приглашение в сеть Orbit", "Вставьте код OG3.…", code: true);
        if (invite != null)
        {
            meshCodeField = invite;
            form.Children.Add(MeshCodeHelp());
            form.Children.Add(MeshRow(MeshButton("Открыть TXT", () => LoadMesh(invite))));
            form.Children.Add(MeshText("Принимайте приглашения только от знакомых. Прямое соединение раскроет собеседнику ваши сетевые адреса.", 14, Muted));
        }
        var mismatch = MeshText("",14,OrbitPalette.Accent,true);
        form.Children.Add(mismatch);
        var submit = MeshButton(create ? "Создать сеть" : settings ? "Сохранить" : offer ? "Создать приглашение" : "Подготовить ответ", () =>
        {
            if (invite!=null && OpenSavedInvitation(invite.Text)) return;
            if (invite!=null && ReadInvite(invite.Text) is {} card && card.Room==s.Room && card.Target==s.Self &&
                s.Members.FirstOrDefault(m=>m.ID==card.Sender && m.Approved) is {} existing)
            { RecoverMember(s,existing,invite.Text); return; }
            if (s.Established && !settings && Route() != s.Stun)
            {
                if (!MeshAsk("Сохранить новый способ подключения к этой сети? Действующие соединения сохранятся.")) return;
                SaveRouteAndContinue(s, Route(), offer, invite?.Text ?? "");
                return;
            }
            ManualMesh(create ? "create" : settings ? "settings" : offer ? "offer" : "answer", code: invite?.Text ?? "",
                alias: alias?.Text ?? s.Alias, name: name?.Text ?? "", share: share.IsChecked == true, stun: Route(),
                publish:create && publish.IsChecked==true);
        }, true);
        void Validate()
        {
            if (internet && stunField.Text.Length == 0 && !stunField.IsKeyboardFocused) stunField.Text = "stun:stun.l.google.com:19302";
            stunBox.Visibility = internet ? Visibility.Visible : Visibility.Collapsed;
            localHint.Visibility = internet ? Visibility.Collapsed : Visibility.Visible;
            foreach (var b in new[] { lan,wan })
            {
                bool selected = (b == wan) == internet;
                b.Background = selected ? OrbitPalette.Accent : MeshControl;
                ((TextBlock)b.Content).Foreground = selected ? Dark : Text;
            }
            var card = invite == null ? null : ReadInvite(invite.Text);
            if (invite != null)
            {
                var existing = card is {} hint ? SavedNetwork(hint.Room,hint.Target) : null;
                var caption = existing!=null ? "Открыть мою сеть" : "Подготовить ответ";
                ((TextBlock)submit.Content).Text=caption;
                System.Windows.Automation.AutomationProperties.SetName(submit,caption);
                if (existing is {} saved)
                {
                    mismatch.Text=$"Сеть «{saved.Profile.Name}» уже есть на этом ПК. Откройте её, чтобы сохранить свой адрес и контакты.";
                    mismatch.Visibility=Visibility.Visible;
                    submit.IsEnabled=true;
                    return;
                }
            }
            bool? wanted = card?.Internet;
            bool conflict = wanted.HasValue && wanted != internet;
            mismatch.Text = conflict ? "Выберите способ подключения друга «" + (wanted == true ? "Через интернет" : "Локальная сеть") + "»." : "";
            mismatch.Visibility = conflict ? Visibility.Visible : Visibility.Collapsed;
            submit.IsEnabled = (alias == null || alias.Text.Trim().Length != 0) &&
                (name == null || name.Text.Trim().Length != 0) &&
                (!internet || Route().Length is > 0 and <= 270) && !conflict &&
                (invite == null || OrbitJoinCode.Parse(invite.Text) is { Network: true, Answer: false });
        }
        lan.Click += (_,_) => { internet = false; Validate(); };
        wan.Click += (_,_) => { internet = true; Validate(); };
        foreach (var e in new[] { alias, name, invite, stunField })
            if (e != null) e.TextChanged += (_, _) => Validate();
        Validate();
        form.Children.Add(MeshRow(submit, MeshButton("Назад", () => MeshPage("home"))));
        var formCard = MeshTile(false, form);
        meshBody.Children.Add(settings ? formCard : NetworkIntro(formCard));
        if (settings)
            meshBody.Children.Add(MeshTile(false, MeshText("Профиль на этом ПК", 18, Text, true),
                MeshText(s.Admin ? "При удалении профиля вы потеряете права администратора. Для временного выхода выберите «Отключиться»." :
                    "При удалении профиля будут удалены ваш адрес и локальные подключения. Остальные участники сохранят связь.", 14, Muted),
                MeshRow(MeshButton("Удалить профиль сети", () => LeaveProfile(s), danger: true))));
    }

    async void SaveRouteAndContinue(GroupStatus previous, string route, bool offer, string code)
    {
        if (manualBusy || meshClosed || mesh.Room != previous.Room || mesh.Pending != null) return;
        manualBusy = true;
        meshBody.IsEnabled = false;
        GroupStatus? saved;
        try
        {
            saved = await MeshCommand("settings",alias:previous.Alias,share:previous.Share,stun:route);
        }
        finally { manualBusy = false; meshBody.IsEnabled = true; RefreshDirectory(); }
        if (saved == null || meshClosed || saved.Room != previous.Room || saved.Error != "" || saved.Stun != route) return;
        if (!offer && meshCodeField != null) meshCodeField.Text = code;
        if (IsVisible && meshPage == (offer ? "invite" : "join")) ManualMesh(offer ? "offer" : "answer", code, stun:route);
    }

    void MeshInvitation(GroupPending p)
    {
        var card = MeshStack();
        if (!string.IsNullOrEmpty(p.PathHint)) card.Children.Add(MeshText(p.PathHint, 13, Muted));
        void Act(string action, string code = "") =>
            ManualMesh(action, code, peer: p.Peer, ticket: p.Ticket, session: p.Session);
        if (p.Name.Length != 0) card.Children.Add(MeshText(p.Name, 16, OrbitPalette.Accent, true));
        if (p.Coordinated)
        {
            card.Children.Add(MeshText("Восстанавливаем связь через сервер",20,Text,true));
            card.Children.Add(MeshText("Проверяем знакомое устройство. Права доступа и режим VPN не меняются.",14,Muted));
            if (mesh.Members.Any(m=>m.ID==p.Peer && m.Approved))
                card.Children.Add(MeshRow(MeshButton("Приостановить",()=>SetReconnectPause(p.Peer,true))));
            meshBody.Children.Add(MeshTile(true,card));
            if (mesh.Established) MeshDashboard();
            return;
        }
        if (IsReturning(p.Ticket))
        {
            card.Children.Add(MeshText("Восстанавливаем связь",22,Text,true));
            card.Children.Add(MeshText("Обмениваемся зашифрованными данными и проверяем ранее привязанный ПК. Остановить попытки можно в любой момент.",14,Muted));
            var automatic=MeshRow(MeshButton("Приостановить",()=>Act("cancel")));
            var snapshot=mesh;
            if (snapshot.Members.FirstOrDefault(m=>m.Approved && m.ID==p.Peer) is {} device)
                automatic.Children.Add(MeshButton("Код восстановления…",()=>RecoverMember(snapshot,device)));
            card.Children.Add(automatic);
            meshBody.Children.Add(MeshTile(true,card));
            if (mesh.Established) MeshDashboard();
            return;
        }
        if (p.Recovery) card.Children.Add(MeshText("Восстановление связи   ·   "+mesh.Name,14,OrbitPalette.Accent,true));
        bool fromBot=coordinator?.VisitTicket(p.Ticket)==true;
        if (fromBot)
            card.Children.Add(MeshText("Приглашение через бота. После первой сверки и взаимного разрешения связь будет восстанавливаться автоматически. Это можно отключить в координации.",14,OrbitPalette.Accent));
        switch (p.Stage)
        {
            case "offer" when p.Bridged:
            case "answer" when p.Bridged:
                card.Children.Add(MeshText($"Обмен кодами   ·   {p.ViaName}", 22, Text, true));
                card.Children.Add(MeshText("Идёт обмен приглашениями. После соединения сравните код с другом лично и выберите доступ. Дальше общий знакомый для связи не нужен.", 14, Muted));
                card.Children.Add(meshTime);
                card.Children.Add(MeshRow(MeshButton("Обменяться вручную", () => Act("bridge-manual"))));
                break;
            case "offer" when ViaDirectory(p):
            case "answer" when ViaDirectory(p):
                card.Children.Add(MeshText("Обмениваемся кодами",22,Text,true));
                card.Children.Add(MeshText("Orbit передаёт коды через действующее соединение. Когда связь будет установлена, сверьте код с другом.",14,Muted));
                card.Children.Add(meshTime);
                break;
            case "offer" when fromBot:
            case "answer" when fromBot:
                card.Children.Add(MeshText("Обмен через бота",22,Text,true));
                card.Children.Add(MeshText("Дождитесь ответа собеседника и сверьте код на обоих ПК.",15,Muted));
                card.Children.Add(meshTime);
                break;
            case "offer":
            case "answer":
                bool offer = p.Stage == "offer";
                bool reconnect = offer && mesh.Established && !mesh.Admin;
                card.Children.Add(MeshText(offer && p.Recovery ? "Код восстановления" : reconnect ? "Код для подключения" : offer ? "Передайте приглашение" : "Передайте ответ", 22, Text, true));
                card.Children.Add(MeshText(offer && p.Recovery ? "Передайте код выбранному другу. В этой же сети ему нужно открыть «••• → Код восстановления» рядом с вашим именем и прислать ответ GA3." :
                    reconnect ? "Передайте код участнику этой сети. После подключения включите координацию на обоих ПК для автоматического восстановления связи." : offer ?
                    "Отправьте код одному человеку в личной переписке. Попросите его принять приглашение и прислать ответ." :
                    "Отправьте этот код тому, кто пригласил вас. Дождитесь, пока собеседник введёт ответ.", 15, Muted));
                card.Children.Add(meshTime);
                card.Children.Add(MeshRow(MeshButton("Копировать код", () => CopyMesh(p.Code), true),
                    MeshButton("Сохранить TXT", () => SaveMesh(p.Code, offer))));
                card.Children.Add(MeshText("Код содержит сетевые адреса. Не публикуйте его.", 14, Muted));
                if (offer)
                {
                    var reply = MeshField(card, "Ответ участника", "Вставьте код GA3.…", code: true);
                    meshCodeField = reply;
                    if (!p.Recovery) card.Children.Add(MeshCodeHelp());
                    var go = MeshButton("Соединиться", () => Act("finish", reply.Text), true);
                    go.IsEnabled = false;
                    reply.TextChanged += (_, _) => go.IsEnabled = OrbitJoinCode.Parse(reply.Text) is { Network:true, Answer:true };
                    card.Children.Add(MeshRow(go, MeshButton("Открыть TXT", () => LoadMesh(reply,answer:true))));
                }
                break;
            case "verify":
                card.Children.Add(MeshText("Сверьте код голосом", 22, Text, true));
                if (!p.Recovery && p.Name.Length!=0 && mesh.Members.Any(m=>m.ID!=p.Peer && string.Equals(m.Name.Trim(),p.Name.Trim(),StringComparison.OrdinalIgnoreCase)))
                    card.Children.Add(MeshText("Такое имя уже есть у другого устройства. Если друг просто сменил Wi-Fi, отмените подключение и откройте прежний профиль в «Мои сети». Подтверждайте только новое устройство.",14,OrbitPalette.Accent,true));
                card.Children.Add(MeshText("Позвоните знакомому по независимому каналу. Сравните все три группы символов. При любом отличии отмените подключение.", 15, Muted));
                var verification = MeshText(p.Verify, 26, Text, true);
                verification.FontFamily = new FontFamily("Cascadia Mono, Consolas");
                verification.TextAlignment = TextAlignment.Center;
                verification.Margin = default;
                var codePanel = Panel(Chrome(ThemeTone.Inset, "#C512182B"), 14, new Thickness(10, 13, 10, 13), MeshRule);
                codePanel.Margin = new Thickness(0, 6, 3, 12);
                codePanel.Child = verification;
                card.Children.Add(codePanel);
                card.Children.Add(MeshText(p.Remote ? "Собеседник подтвердил совпадение" : "Ждём подтверждения собеседника", 14, Muted));
                if (!p.Local)
                {
                    var verify = MeshButton("Код совпадает", () => Act("confirm"), true);
                    verify.IsEnabled = p.Capable && p.Verify != "" && p.Session != "" && p.Peer != "";
                    card.Children.Add(MeshRow(verify));
                }
                else card.Children.Add(MeshText("Вы подтвердили совпадение", 15));
                break;
            case "allow" when p.Recovery:
                card.Children.Add(MeshText("Сохранить прежний доступ",22,Text,true));
                card.Children.Add(MeshText(p.Allowed ? "Разрешение VPN сохранится. Для доступа его нужно включить на обоих устройствах." :
                    "Orbit Network. Разрешение на доступ по VPN останется выключенным.",15,Muted));
                if (!p.Local) card.Children.Add(MeshRow(MeshButton("Восстановить связь",()=>Act("allow"),true)));
                else card.Children.Add(MeshText("Ждём подтверждения друга",14,Muted));
                break;
            case "allow":
                card.Children.Add(MeshText("Какой доступ дать участнику?", 22, Text, true));
                card.Children.Add(MeshText($"Сеть «{mesh.Name}»", 15, Muted));
                card.Children.Add(MeshText("«Orbit Network» сохраняет общение без сетевого доступа к ПК. «Полноценный VPN» разрешает другу подключаться к сетевым службам ПК, когда оба включат VPN. Разрешение можно отозвать в списке участников.", 15));
                card.Children.Add(MeshText(p.Remote ? "Друг уже выбрал режим" : "Ждём решения друга", 14, Muted));
                if (!p.Local) card.Children.Add(MeshModes(() => Act("allow-chat"), () => Act("allow-vpn"),
                    "Разрешить доступ к сетевым службам ПК, когда оба участника включат VPN."));
                else card.Children.Add(MeshText("Вы подтвердили подключение"));
                break;
            default:
                card.Children.Add(MeshText(p.Stage == "checking" ? "Код принят. Проверяем сетевой путь…" : "Готовим подключение…", 20, Text, true));
                card.Children.Add(MeshText("Остальные соединения продолжают работать.", 14, Muted));
                break;
        }
        var controls = MeshRow(MeshButton("Отменить", () => Act("cancel"), danger: true));
        if (mesh.Active || mesh.Starting)
            controls.Children.Add(MeshButton("Вернуться к «Orbit Network»", () => ManualMesh("stop")));
        card.Children.Add(controls);
        meshBody.Children.Add(MeshTile(true, card));
    }

    void CopyMesh(string text)
    {
        try
        {
            Clipboard.SetText(text);
            MeshNotice("Скопировано в буфер обмена.");
        }
        catch (System.Runtime.InteropServices.ExternalException) { MeshNotice("Буфер обмена недоступен. Попробуйте ещё раз."); }
    }

    void SaveMesh(string code, bool offer)
    {
        var save = new SaveFileDialog { Filter = "Текстовый файл (*.txt)|*.txt", DefaultExt = ".txt",
            FileName = offer ? "Orbit-приглашение.txt" : "Orbit-ответ.txt", OverwritePrompt = true };
        try
        {
            if (save.ShowDialog(Host) != true) return;
            if (!string.Equals(Path.GetExtension(save.FileName), ".txt", StringComparison.OrdinalIgnoreCase))
            {
                MeshNotice("Выберите файл с расширением .txt.");
                return;
            }
            File.WriteAllText(save.FileName, code, new UTF8Encoding(false));
            MeshNotice("Код сохранён. Передайте файл лично.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { MeshNotice("Не удалось сохранить файл."); }
    }

    void LoadMesh(TextBox field, bool answer=false)
    {
        var open = new OpenFileDialog { Filter = "Текстовый файл (*.txt)|*.txt", CheckFileExists = true };
        try
        {
            if (open.ShowDialog(Host) != true) return;
            using var file = open.OpenFile();
            if (file.Length > 30000) { MeshNotice("Файл слишком большой для приглашения."); return; }
            using var reader = new StreamReader(file, Encoding.UTF8, true);
            var buffer = new char[30001];
            string value = new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length)).Trim();
            if (OrbitJoinCode.Parse(value) is not { Network:true } parsed || parsed.Answer != answer)
            { MeshNotice("Нужен код сети Orbit для текущего шага."); return; }
            if (!string.IsNullOrWhiteSpace(field.Text) && field.Text != parsed.Value)
            { MeshNotice("Очистите поле перед заменой кода."); return; }
            field.Text = parsed.Value;
            MeshNotice("");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { MeshNotice("Не удалось открыть файл."); }
    }
}
