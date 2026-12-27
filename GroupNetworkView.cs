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

    static DockPanel MeshStep(string number, string title, string detail)
    {
        var badge = Panel(Chrome(ThemeTone.Control, "#FF30374D"), 11, stroke: MeshRule);
        badge.Width = badge.Height = 32;
        badge.Margin = new Thickness(0, 0, 12, 0);
        badge.VerticalAlignment = VerticalAlignment.Top;
        var value = Label(number, 14, Text, true);
        value.HorizontalAlignment = HorizontalAlignment.Center;
        badge.Child = value;
        var name = MeshText(title, 15, Text, true);
        name.Margin = new Thickness(0, 0, 0, 2);
        return new DockPanel
        {
            Margin = new Thickness(0, 6, 0, 4),
            Children = { badge, MeshStack(name, MeshText(detail, 14, Muted)) }
        };
    }

    static Border MeshMember(GroupMember item, string status, WrapPanel actions)
    {
        var name = MeshText(item.Name + (item.Founder ? "   ·   Создатель" : ""), 16, Text, true);
        name.Margin = new Thickness(0, 0, 0, 2);
        var details = MeshText($"{item.Address}   ·   {status}", 13, Muted);
        details.Margin = default;
        var identity = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        identity.Children.Add(MeshEmblem("\uE7F4", 37, item.Active));
        identity.Children.Add(MeshStack(name, details));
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
        var status = new DockPanel { VerticalAlignment = VerticalAlignment.Center, Children = { meshLight, meshSubhead } };
        meshCoordination = MeshButton("Координация", () => OpenNetworkCoordination());
        meshCoordination.IsEnabled = false;
        meshCoordination.ToolTip = "Дополнительно · приглашения и повторное подключение через Telegram";
        var stop = MeshButton("Отключиться", Close, danger: true);
        stop.ToolTip = "Завершить сеансы этой сети на вашем ПК. Профиль сохранится.";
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
        MeshPage(mesh.Established ? "invite" : "create");
    }

    static bool? InviteRoute(string code)
    {
        if (OrbitJoinCode.Parse(code) is not { Network:true, Answer:false } parsed) return null;
        try
        {
            string value = parsed.Value[4..].Replace('-','+').Replace('_','/');
            var raw = Convert.FromBase64String(value.PadRight((value.Length+3)/4*4,'='));
            using var card = System.Text.Json.JsonDocument.Parse(raw);
            if (card.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object ||
                !card.RootElement.TryGetProperty("Code",out _)) return null;
            return card.RootElement.TryGetProperty("Extended",out var flag) && flag.ValueKind == System.Text.Json.JsonValueKind.True;
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException) { return null; }
    }

    // The common code picker can only populate the current manual form. The
    // user still chooses whether to reply or establish a direct connection.
    internal string? FillMeshCode(string code, bool answer)
    {
        if (meshClosed || !meshLoaded) return "Дождитесь открытия сети Orbit.";
        ShowNetworkMain();
        if (manualBusy || joining!=null) return "Дождитесь завершения текущего действия.";
        code = code.Trim();
        if (code.Length is < 5 or > 28000 || !code.StartsWith(answer ? "GA3." : "OG3.", StringComparison.Ordinal))
            return "Проверьте код сети Orbit.";
        if (answer)
        {
            if (mesh.Pending is not { Stage: "offer" } offer || drawn?.Pending?.Ticket != offer.Ticket ||
                coordinator?.AutoTicket(offer.Ticket) == true || coordinator?.VisitTicket(offer.Ticket) == true)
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
        MeshText("Для чата без VPN используйте вкладку «Прямая связь».", 13, Muted);

    // Ignore traffic, transient coordination payloads and the countdown when
    // comparing the layout. A poll must never interrupt typing or focus.
    static bool SameMeshPage(GroupStatus a, GroupStatus b, string page)
    {
        if (a.Room != b.Room || a.Stun != b.Stun || a.Self != b.Self || a.Alias != b.Alias || a.Share != b.Share ||
            a.Name != b.Name || a.Joining != b.Joining || a.Founder != b.Founder || a.Address != b.Address) return false;
        var p = a.Pending;
        var q = b.Pending;
        if (p != q && (p == null || q == null || p with { Seconds = 0 } != q with { Seconds = 0 })) return false;
        if (p != null || page != "home") return true;
        if (a.Active != b.Active || a.Ready != b.Ready || a.Starting != b.Starting ||
            a.Members.Length != b.Members.Length || !a.Hints.SequenceEqual(b.Hints)) return false;
        for (int i = 0; i < a.Members.Length; i++)
        {
            var m = a.Members[i];
            var n = b.Members[i];
            if (m.ID != n.ID || m.Name != n.Name || m.Founder != n.Founder || m.Ticket != n.Ticket ||
                m.Linked != n.Linked || m.Remote != n.Remote || m.Allowed!=n.Allowed || m.Address != n.Address || m.Active != n.Active) return false;
        }
        return true;
    }

    Button meshStop=null!;
    void DrawMesh()
    {
        var s = mesh;
        if (lastIssue != s.Error || meshAlert.Text.StartsWith("Нет ответа", StringComparison.Ordinal))
            MeshNotice(lastIssue = s.Error);
        var pending = s.Pending;
        meshStop.Visibility = s.Established || Failed ? Visibility.Visible : Visibility.Collapsed;
        profilePicker.Visibility = s.Established || Host.NetworkPreferences.Networks.Count>0 ? Visibility.Visible : Visibility.Collapsed;
        meshCoordination.IsEnabled = joining==null && (!s.Joining || coordinator?.Visiting==true);
        meshLight.Background = s.Active ? OrbitPalette.Accent : Muted;
        meshSubhead.Text = s.Starting ? "Включаем адаптер…" :
            s.Active ? $"В сети  ·  {s.Members.Count(m => m.Active)} из {s.Members.Length}" :
            s.Established ? "VPN выключен" : "Сети Orbit";
        if (pending != null) meshTime.Text = pending.Seconds > 0 ?
            $"Код действует ещё {pending.Seconds / 60}:{pending.Seconds % 60:00}" : "Ожидаем соединения…";
        ulong tx = 0, rx = 0;
        foreach (var m in s.Members) { tx += m.Tx; rx += m.Rx; }
        meshMeter.Text = $"Передано {MeshBytes(tx)}   ·   Получено {MeshBytes(rx)}";
        if (drawn != null && drawnPage == meshPage && SameMeshPage(drawn, s, meshPage)) return;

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
        if (coordinator?.Invitation is { } invite)
            meshBody.Children.Add(MeshTile(true,MeshText(invite,18,Text,true),MeshRow(
                MeshButton("Посмотреть",OpenNetworkCoordination,true),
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

    void MeshWelcome()
    {
        var welcome = MeshTile(false,
            MeshText("Виртуальная сеть", 22, Text, true),
            MeshStep("1", "Создайте сеть или выберите сеть друга", "Сети знакомых появляются здесь, когда вы на связи и они разрешили показ."),
            MeshStep("2", "Подтвердите участников", "Сверьте код и решите, кому разрешить доступ к вашему ПК."),
            MeshStep("3", "Включите VPN для игры", "Каждый включает его у себя. Для чатов и звонков VPN не требуется."),
            MeshRow(MeshButton("Создать сеть", () => MeshPage("create"), true),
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
        var copy=MeshText("Играйте с друзьями по локальной сети, даже если вы в разных городах. У каждого ПК свой постоянный адрес.",15,Muted);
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

    void MeshDashboard()
    {
        var s = mesh;
        var toggle = s.Active || s.Starting
            ? MeshButton(s.Starting ? "Отменить включение" : "Выключить VPN", () => ManualMesh("stop"))
            : MeshButton("Включить VPN", () => ManualMesh("start"), true);
        toggle.IsEnabled = s.Active || s.Starting || s.Ready;
        var address = MeshText(s.Address, 20, Text, true);
        address.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        var route=s.Stun != "" ? "Через интернет" : "Локальная сеть";
        var overview = MeshStack(MeshText(s.Name, 24, Text, true),
            MeshText($"{s.Alias}   ·   {(s.Founder ? "Создатель" : "Участник")}   ·   {route}", 14, Muted));
        if (s.Active) overview.Children.Add(meshMeter);
        else overview.Children.Add(MeshText(s.Ready ? "При включении VPN Windows может запросить разрешение." :
            s.Members.Any(m=>m.Linked) ? "Разрешите VPN хотя бы одному подключённому участнику." :
            "Чтобы включить VPN, подключите хотя бы одного участника.", 14, Muted));
        var copy=MeshButton("Копировать IP",()=>CopyMesh(s.Address));
        var hostTile=MeshStack(MeshText("Ваш адрес",12,Muted),address);
        hostTile.Margin=new Thickness(0,0,15,0);
        var info=new DockPanel {Children={MeshEmblem("\uE968",54),overview}};
        meshBody.Children.Add(MeshTile(true,MeshActionLine(info,MeshRow(hostTile,copy),717),
            MeshRow(toggle,MeshButton("Настройки сети", () => MeshPage("settings")))));
        if (s.Pending==null) ShowDirectory();
        if (joining is {Ticket:null}) return;
        var manual=new ContextMenu();
        var invite=MeshButton("Добавить участника",()=>manual.IsOpen=true,true);
        manual.PlacementTarget=invite;
        OrbitSession.AddMenu(manual,"Создать приглашение",PrepareInvitation);
        OrbitSession.AddMenu(manual,"Ввести код сети",()=>MeshPage("join"));
        OrbitSession.AddMenu(manual,"Через бота…",OpenNetworkCoordination);
        var title=MeshActionLine(MeshStack(MeshText($"Участники   ·   {s.Members.Length}", 19, Text, true),
            MeshText("Доступ к этому ПК можно отключить отдельно от чата.", 13, Muted)),MeshRow(invite),600);
        title.Margin=new Thickness(6,5,0,8);
        meshBody.Children.Add(title);
        foreach (var item in s.Members.OrderByDescending(m => m.Active).ThenByDescending(m => m.Linked).ThenBy(m => m.Name))
        {
            string note = !item.Allowed ? item.Linked ? "Только чат" : "Не в сети · VPN запрещён" :
                item.Active ? "VPN активен" : item.Linked ? item.Remote ? "Ждёт включения VPN у вас" :
                "Связь есть · VPN у друга выключен" : "Нет соединения";
            var access=MeshButton(item.Allowed?"Запретить VPN":"Разрешить VPN",()=>
            {
                if (!item.Allowed && !MeshAsk($"Разрешить «{item.Name}» доступ к сетевым службам этого ПК, когда оба VPN включены?")) return;
                ManualMesh(item.Allowed?"vpn-off":"vpn-on",peer:item.ID,ticket:item.Ticket);
            });
            var details = new ContextMenu();
            var more=MeshButton("•••",()=>details.IsOpen=true);
            more.ToolTip="Действия с участником";
            details.PlacementTarget=more;
            OrbitSession.AddMenu(details,"Копировать IP",()=>CopyMesh(item.Address));
            OrbitSession.AddMenu(details,"Забыть участника…",()=>
            {
                if (MeshAsk($"Удалить участника «{item.Name}» и завершить прямое соединение?"))
                    ManualMesh("forget",peer:item.ID,ticket:item.Ticket);
            });
            meshBody.Children.Add(MeshMember(item, note,
                MeshRow(MeshChatButton(item.ID),access,item.Linked
                    ? MeshButton("Отключить", () => ManualMesh("disconnect", peer: item.ID, ticket: item.Ticket))
                    : MeshButton("Пригласить", () => ManualMesh("offer", peer: item.ID)),more)));
        }
        if (s.Hints.Length == 0) return;
        var hints = MeshStack(MeshText("Знакомы участникам", 18, Text, true),
            MeshText("Эти имена передали ваши собеседники. Доступ закрыт до личной сверки. Отправьте приглашение тому, с кем хотите связаться.", 14, Muted));
        foreach (var h in s.Hints)
            hints.Children.Add(MeshText(h.Alias, 15));
        meshBody.Children.Add(MeshTile(false, hints));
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
        var share = new CheckBox { Content = MeshText("Показывать моё имя и адрес знакомым участников", 14),
            Foreground = Text, IsChecked = s.Share, Margin = new Thickness(0, 3, 0, 7) };
        if (alias != null && !create) form.Children.Add(share);
        var publish=new CheckBox { Content=MeshText("Показать название сети друзьям онлайн",14),IsChecked=true,
            Foreground=Text, Margin=new Thickness(0,2,0,3) };
        if (create)
        {
            form.Children.Add(publish);
            form.Children.Add(MeshText("Локальные контакты и собеседник по прямой связи смогут запросить вход. Подключение только с вашего согласия.",13,Muted));
        }
        bool internet = s.Stun != "";
        var lan = MeshButton("Одна сеть", null);
        var wan = MeshButton("Через интернет", null);
        form.Children.Add(MeshText("Как вы подключены?", 14, Text, true));
        form.Children.Add(MeshRow(lan,wan));
        var stunBox = MeshStack();
        var stunField = MeshField(stunBox, "Адрес службы на этом ПК", "stun:имя:порт", s.Stun);
        stunField.MaxLength = 271;
        string Route() => internet ? stunField.Text.Trim() : "";
        meshFormEdited = () => name?.Text.Length > 0 || alias != null && alias.Text != s.Alias ||
            share.IsChecked != s.Share || Route() != s.Stun;
        stunBox.Children.Add(MeshText("Для разных роутеров. Служба STUN увидит ваш IP и UDP-порт. Адреса подключения получит и друг.", 14, Muted));
        form.Children.Add(stunBox);
        var localHint = MeshText("Для одного Wi-Fi, локальной сети или VPN. Адреса подключения получит только друг.",14,Muted);
        form.Children.Add(localHint);
        var invite = create || settings || offer ? null : MeshField(form, "Приглашение в сеть ПК", "Вставьте код OG3.…", code: true);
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
            if (s.Established && !settings && Route() != s.Stun)
            {
                if (!MeshAsk("Сохранить новый режим для этой сети на данном ПК? Действующие соединения сохранятся.")) return;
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
            bool? wanted = invite == null ? null : InviteRoute(invite.Text);
            bool conflict = wanted.HasValue && wanted != internet;
            mismatch.Text = conflict ? "Выберите режим друга «" + (wanted == true ? "Через интернет" : "Одна сеть") + "»." : "";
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
                MeshText("После выхода удалятся ваш постоянный адрес и список участников. Прямые соединения остальных компьютеров сохранятся.", 14, Muted),
                MeshRow(MeshButton("Выйти из сети", () =>
                {
                    if (MeshAsk($"Выйти из сети «{s.Name}» и удалить локальный профиль?")) ManualMesh("leave");
                }, danger: true))));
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
        if (coordinator?.AutoTicket(p.Ticket)==true)
        {
            card.Children.Add(MeshText("Восстанавливаем связь",22,Text,true));
            card.Children.Add(MeshText("Обмениваемся зашифрованными данными и проверяем ранее привязанный ПК. Остановить попытки можно в любой момент.",14,Muted));
            card.Children.Add(MeshRow(MeshButton("Приостановить",()=>Act("cancel"))));
            meshBody.Children.Add(MeshTile(true,card));
            if (mesh.Established) MeshDashboard();
            return;
        }
        bool fromBot=coordinator?.VisitTicket(p.Ticket)==true;
        if (fromBot)
            card.Children.Add(MeshText("Приглашение через бота. После первой сверки и взаимного разрешения связь будет восстанавливаться автоматически. Это можно отключить в координации.",14,OrbitPalette.Accent));
        switch (p.Stage)
        {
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
                card.Children.Add(MeshText(offer ? "Передайте приглашение" : "Передайте ответ", 22, Text, true));
                card.Children.Add(MeshText(offer ?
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
                    card.Children.Add(MeshCodeHelp());
                    var go = MeshButton("Соединиться", () => Act("finish", reply.Text), true);
                    go.IsEnabled = false;
                    reply.TextChanged += (_, _) => go.IsEnabled = OrbitJoinCode.Parse(reply.Text) is { Network:true, Answer:true };
                    card.Children.Add(MeshRow(go, MeshButton("Открыть TXT", () => LoadMesh(reply))));
                }
                break;
            case "verify":
                card.Children.Add(MeshText("Сверьте код голосом", 22, Text, true));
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
            case "allow":
                card.Children.Add(MeshText("Что разрешить участнику?", 22, Text, true));
                card.Children.Add(MeshText($"Сеть «{mesh.Name}»", 15, Muted));
                card.Children.Add(MeshText("Для переписки достаточно чата. Если разрешить VPN, друг сможет подключаться к сетевым службам вашего ПК, когда вы оба включите VPN. Разрешение можно изменить в списке участников.", 15));
                card.Children.Add(MeshText(p.Remote ? "Друг уже выбрал режим" : "Ждём решения друга", 14, Muted));
                if (!p.Local) card.Children.Add(MeshRow(MeshButton("Только чат", () => Act("allow-chat"), true),
                    MeshButton("Чат и доступ по VPN", () => Act("allow-vpn"))));
                else card.Children.Add(MeshText("Вы подтвердили подключение"));
                break;
            default:
                card.Children.Add(MeshText(p.Stage == "checking" ? "Код принят. Проверяем сетевой путь…" : "Готовим подключение…", 20, Text, true));
                card.Children.Add(MeshText("Остальные соединения продолжают работать.", 14, Muted));
                break;
        }
        var controls = MeshRow(MeshButton("Отменить", () => Act("cancel"), danger: true));
        if (mesh.Active || mesh.Starting)
            controls.Children.Add(MeshButton("Выключить адаптер", () => ManualMesh("stop")));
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

    void LoadMesh(TextBox field)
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
            if (OrbitJoinCode.Parse(value) is not { Network:true } parsed || parsed.Answer != (mesh.Pending?.Stage == "offer"))
            { MeshNotice("Нужен код сети ПК для текущего шага."); return; }
            if (!string.IsNullOrWhiteSpace(field.Text) && field.Text != parsed.Value)
            { MeshNotice("Очистите поле перед заменой кода."); return; }
            field.Text = parsed.Value;
            MeshNotice("");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { MeshNotice("Не удалось открыть файл."); }
    }
}
