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
    readonly TextBlock meshSubhead = MeshText("Готовим сеть…", 14, Muted);
    readonly TextBlock meshTime = MeshText("", 14, Muted);
    readonly TextBlock meshMeter = MeshText("", 14, Muted);
    Button meshCoordination = null!;
    GroupStatus? drawn;
    string meshPage = "home", drawnPage = "", lastIssue = "";

    static TextBlock MeshText(string text, double size = 15, Brush? ink = null, bool bold = false)
    {
        var label = Label(text, size, ink, bold);
        label.TextWrapping = TextWrapping.Wrap;
        label.Margin = new Thickness(0, 0, 0, 7);
        return label;
    }

    static Button MeshButton(string title, Action run, bool main = false, bool danger = false)
    {
        var button = Button(Label(title, 14, main ? Dark : danger ? Chrome(ThemeTone.Danger, "#FFFFACA8") : Text, true),
            run, main ? OrbitPalette.Accent : Chrome(ThemeTone.Control, "#FF2B3045"), new Thickness(15, 9, 15, 9));
        button.Margin = new Thickness(0, 3, 8, 3);
        button.MinHeight = 40;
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
        var surface = Panel(highlight ? Chrome(ThemeTone.Selected, "#FF282F49") : Chrome(ThemeTone.Surface, "#FF1D2336"),
            21, new Thickness(20, 17, 15, 15), Line);
        surface.Margin = new Thickness(0, 0, 0, 12);
        surface.Child = MeshStack(elements);
        return surface;
    }

    void BuildMeshWindow()
    {
        Title = "Сеть Orbit";
        MinWidth = 455;
        MinHeight = 420;
        Width = Math.Clamp(SystemParameters.WorkArea.Width * .62, MinWidth, 905);
        Height = Math.Clamp(SystemParameters.WorkArea.Height * .85, MinHeight, 795);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SourceInitialized += (_, _) => Native.SetDarkTitle(this, !OrbitPalette.IsLight);
        Background = Chrome(ThemeTone.Window, "#FF101425");
        Foreground = Text;
        UseLayoutRounding = true;
        Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        var layout = new DockPanel { Margin = new Thickness(20, 18, 14, 14), MaxWidth = 1120 };
        Content = layout;

        var icon = Panel(Chrome(ThemeTone.Selected, "#FF282F49"), 18);
        icon.Width = icon.Height = 54;
        icon.Margin = new Thickness(0, 0, 15, 0);
        icon.Child = Glyph("\uE968", 25, OrbitPalette.Accent);
        var head = new DockPanel { Margin = new Thickness(0, 0, 6, 12) };
        DockPanel.SetDock(head, Dock.Top);
        layout.Children.Add(head);
        head.Children.Add(icon);
        var hide = MeshButton("Свернуть в фон", Hide);
        hide.VerticalAlignment = VerticalAlignment.Center;
        hide.ToolTip = "Сеть работает, пока открыт Orbit. Вернуться можно из главного меню.";
        DockPanel.SetDock(hide, Dock.Right);
        head.Children.Add(hide);
        head.Children.Add(MeshStack(MeshText("Сеть Orbit", 25, Text, true), meshSubhead));

        meshCoordination = MeshButton("Координация", () => OpenNetworkCoordination());
        meshCoordination.IsEnabled = false;
        var bottom = MeshRow(meshCoordination, MeshButton("Закрыть и отключить", Close, danger: true));
        bottom.Margin = new Thickness(0, 7, 0, 0);
        DockPanel.SetDock(bottom, Dock.Bottom);
        layout.Children.Add(bottom);
        meshAlert.Visibility = Visibility.Collapsed;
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
        meshSubhead.Text = "Модуль недоступен";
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
                m.Linked != n.Linked || m.Remote != n.Remote || m.Address != n.Address || m.Active != n.Active) return false;
        }
        return true;
    }

    void DrawMesh()
    {
        var s = mesh;
        if (lastIssue != s.Error || meshAlert.Text.StartsWith("Нет ответа", StringComparison.Ordinal))
            MeshNotice(lastIssue = s.Error);
        var pending = s.Pending;
        meshCoordination.IsEnabled = !s.Joining || coordinator?.Visiting==true;
        meshSubhead.Text = s.Starting ? "Включаем адаптер…" :
            s.Active ? $"В сети  ·  {s.Members.Count(m => m.Active)} из {s.Members.Length}" :
            s.Established ? "Адаптер выключен" : "Прямые соединения";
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
        else if (meshPage == "join" || meshPage == "create" || meshPage == "settings") MeshForm();
        else if (!s.Established) MeshWelcome();
        else MeshDashboard();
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
        meshBody.Children.Add(MeshTile(true,
            MeshText("Общая сеть для своих", 23, Text, true),
            MeshText("Подключайтесь друг к другу напрямую. У каждого компьютера свой постоянный адрес. Можно играть и обращаться к доступным службам по этому адресу.", 15, Muted),
            MeshRow(MeshButton("Создать сеть", () => MeshPage("create"), true),
                MeshButton("Принять приглашение", () => MeshPage("join")))));
        meshBody.Children.Add(MeshTile(false,
            MeshText("Как это работает", 18, Text, true),
            MeshText("1   Обменяйтесь приглашением и ответом через личный канал.", 15, Muted),
            MeshText("2   Сверьте три группы символов голосом и подтвердите доступ с двух сторон.", 15, Muted),
            MeshText("3   Включите адаптер на каждом ПК. Для связи с новым участником создайте ещё одну пару.", 15, Muted),
            MeshText("Сервер не требуется. Выход создателя не прерывает другие соединения.", 14, OrbitPalette.Accent)));
    }

    readonly System.Collections.Generic.Dictionary<string,Button> meshChatButtons = new();

    Button MeshChatButton(string member)
    {
        var button = MeshButton("Чат", () => OpenNetworkText(member), true);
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
        System.Windows.Automation.AutomationProperties.SetName(button,title);
    }

    void MeshDashboard()
    {
        var s = mesh;
        var toggle = s.Active || s.Starting
            ? MeshButton(s.Starting ? "Отменить включение" : "Выключить адаптер", () => ManualMesh("stop"))
            : MeshButton("Включить адаптер", () => ManualMesh("start"), true);
        toggle.IsEnabled = s.Active || s.Starting || s.Ready;
        var overview = MeshStack(MeshText(s.Name, 23, Text, true),
            MeshText($"{s.Alias}   ·   {(s.Founder ? "Создатель" : "Участник")}", 15, Muted),
            MeshText(s.Address, 21, OrbitPalette.Accent, true));
        if (s.Stun != "") overview.Children.Add(MeshText("Новые соединения   ·   Своя служба STUN", 14, Muted));
        if (s.Active) overview.Children.Add(meshMeter);
        else overview.Children.Add(MeshText(s.Ready ? "Для включения адаптера Windows может запросить разрешение." :
            "Сначала установите прямую связь хотя бы с одним участником.", 14, Muted));
        meshBody.Children.Add(MeshTile(true, overview, MeshRow(toggle,
            MeshButton("Копировать IP", () => CopyMesh(s.Address)),
            MeshButton("Настройки сети", () => MeshPage("settings")))));
        meshBody.Children.Add(MeshTile(false,
            MeshText($"Участники   ·   {s.Members.Length}", 19, Text, true),
            MeshText("Подтверждайте каждую пару отдельно. Доступ получают только участники, с которыми вы установили связь.", 14, Muted),
            MeshRow(MeshButton("Пригласить", () => ManualMesh("offer"), true),
                MeshButton("Ввести приглашение", () => MeshPage("join")))));
        foreach (var item in s.Members.OrderByDescending(m => m.Active).ThenByDescending(m => m.Linked).ThenBy(m => m.Name))
        {
            string note = item.Active ? "В сети" : item.Linked ? item.Remote ? "Ожидает ваш адаптер" :
                "Связь есть, адаптер участника выключен" : "Нет соединения";
            meshBody.Children.Add(MeshTile(false,
                MeshText(item.Name + (item.Founder ? "   ·   Создатель" : ""), 17, Text, true),
                MeshText($"{item.Address}   ·   {note}", 15, item.Active ? OrbitPalette.Accent : Muted),
                MeshRow(MeshChatButton(item.ID),item.Linked
                    ? MeshButton("Отключить", () => ManualMesh("disconnect", peer: item.ID, ticket: item.Ticket))
                    : MeshButton("Пригласить снова", () => ManualMesh("offer", peer: item.ID)),
                    MeshButton("Копировать IP", () => CopyMesh(item.Address)),
                    MeshButton("Забыть", () =>
                    {
                        if (MeshAsk($"Удалить участника «{item.Name}» и завершить прямое соединение?"))
                            ManualMesh("forget", peer: item.ID, ticket: item.Ticket);
                    }, danger: true))));
        }
        if (s.Hints.Length == 0) return;
        var hints = MeshStack(MeshText("Знакомы участникам", 18, Text, true),
            MeshText("Эти имена передали ваши собеседники. Доступ закрыт до личной сверки. Отправьте приглашение тому, с кем хотите связаться.", 14, Muted));
        foreach (var h in s.Hints)
            hints.Children.Add(MeshText(h.Alias, 15));
        meshBody.Children.Add(MeshTile(false, hints));
    }

    bool MeshAsk(string text) => MessageBox.Show(this, text, "Сеть Orbit",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    static TextBox MeshField(StackPanel stack, string name, string hint, string initial = "", bool code = false)
    {
        stack.Children.Add(MeshText(name, 14, Muted));
        var input = Input(out var field, hint, OrbitPalette.Accent, initial);
        field.MaxLength = code ? 28000 : 30;
        field.IsUndoEnabled = !code;
        System.Windows.Automation.AutomationProperties.SetName(field, name);
        input.Margin = new Thickness(0, 0, 0, 12);
        stack.Children.Add(input);
        return field;
    }

    void MeshForm()
    {
        var s = mesh;
        bool create = meshPage == "create", settings = meshPage == "settings";
        var form = MeshStack(MeshText(create ? "Создать сеть" : settings ? "Настройки сети" :
            "Принять приглашение", 22, Text, true));
        var name = create ? MeshField(form, "Название сети", "Например, Свои") : null;
        var alias = !s.Established || settings ? MeshField(form, "Ваше имя в сети", "Как вас увидят другие", s.Alias) : null;
        var share = new CheckBox { Content = MeshText("Показывать моё имя и адрес знакомым участников", 14),
            Foreground = Text, IsChecked = s.Share, Margin = new Thickness(0, 3, 0, 7) };
        if (alias != null) form.Children.Add(share);
        var useStun = new CheckBox { Content = MeshText("Использовать свою службу STUN", 14),
            Foreground = Text, IsChecked = s.Stun != "", Margin = new Thickness(0, 3, 0, 4) };
        var stunBox = MeshStack();
        var stunField = MeshField(stunBox, "Адрес службы на этом ПК", "stun:имя:порт", s.Stun);
        stunField.MaxLength = 280;
        stunBox.Children.Add(MeshText("Помогает соединить ПК из разных сетей. Оператор STUN увидит ваш IP. Адрес службы сохраняется только на этом ПК и применяется к новым соединениям. Оба участника должны выбрать один режим.", 14, Muted));
        if (alias != null)
        {
            form.Children.Add(useStun);
            form.Children.Add(stunBox);
        }
        else
            form.Children.Add(MeshText(s.Stun == "" ? "Режим без внешней службы. Изменить его можно в настройках сети." :
                "Для соединения будет использована служба STUN из настроек сети. Её оператор увидит ваш IP.", 14, Muted));
        var invite = create || settings ? null : MeshField(form, "Личное приглашение", "Вставьте код OG3.…", code: true);
        if (invite != null)
        {
            form.Children.Add(MeshRow(MeshButton("Открыть TXT", () => LoadMesh(invite))));
            form.Children.Add(MeshText("Принимайте приглашения только от знакомых. Прямое соединение раскроет собеседнику ваши сетевые адреса.", 14, Muted));
        }
        var submit = MeshButton(create ? "Создать" : settings ? "Сохранить" : "Подготовить ответ", () =>
            ManualMesh(create ? "create" : settings ? "settings" : "answer", code: invite?.Text ?? "",
                alias: alias?.Text ?? s.Alias, name: name?.Text ?? "", share: share.IsChecked == true,
                stun: useStun.IsChecked == true ? stunField.Text : ""), true);
        void Validate()
        {
            bool enabled = useStun.IsChecked == true;
            stunBox.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            submit.IsEnabled = (alias == null || alias.Text.Trim().Length != 0) &&
                (name == null || name.Text.Trim().Length != 0) &&
                (!enabled || stunField.Text.Trim().Length > 0) &&
                (invite == null || invite.Text.Trim().StartsWith("OG3.", StringComparison.Ordinal));
        }
        useStun.Checked += (_, _) => Validate();
        useStun.Unchecked += (_, _) => Validate();
        foreach (var e in new[] { alias, name, invite, stunField })
            if (e != null) e.TextChanged += (_, _) => Validate();
        Validate();
        form.Children.Add(MeshRow(submit, MeshButton("Назад", () => MeshPage("home"))));
        meshBody.Children.Add(MeshTile(true, form));
        if (settings)
            meshBody.Children.Add(MeshTile(false, MeshText("Профиль на этом ПК", 18, Text, true),
                MeshText("После выхода удалятся ваш постоянный адрес и список участников. Прямые соединения остальных компьютеров сохранятся.", 14, Muted),
                MeshRow(MeshButton("Выйти из сети", () =>
                {
                    if (MeshAsk($"Выйти из сети «{s.Name}» и удалить локальный профиль?")) ManualMesh("leave");
                }, danger: true))));
    }

    void MeshInvitation(GroupPending p)
    {
        var card = MeshStack();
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
                    var go = MeshButton("Соединиться", () => Act("finish", reply.Text), true);
                    go.IsEnabled = false;
                    reply.TextChanged += (_, _) => go.IsEnabled = reply.Text.Trim().StartsWith("GA3.", StringComparison.Ordinal);
                    card.Children.Add(MeshRow(go, MeshButton("Открыть TXT", () => LoadMesh(reply))));
                }
                break;
            case "verify":
                card.Children.Add(MeshText("Сверьте код голосом", 22, Text, true));
                card.Children.Add(MeshText("Позвоните знакомому по независимому каналу. Сравните все три группы символов. При любом отличии отмените подключение.", 15, Muted));
                card.Children.Add(MeshText(p.Verify, 28, OrbitPalette.Accent, true));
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
                card.Children.Add(MeshText("Разрешить прямой доступ?", 22, Text, true));
                card.Children.Add(MeshText($"Сеть «{mesh.Name}»   ·   Ваш адрес {mesh.Address}", 15, Muted));
                card.Children.Add(MeshText("При включённых адаптерах этот участник сможет обращаться к сетевым службам вашего ПК по виртуальному IP. Доступ взаимный и действует до разрыва связи.", 15));
                card.Children.Add(MeshText(p.Remote ? "Собеседник уже разрешил доступ" : "Ожидаем разрешения собеседника", 14, Muted));
                if (!p.Local) card.Children.Add(MeshRow(MeshButton("Разрешить доступ", () => Act("allow"), true)));
                else card.Children.Add(MeshText("Вы разрешили доступ"));
                break;
            default:
                card.Children.Add(MeshText("Устанавливаем прямую связь…", 20, Text, true));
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
            if (save.ShowDialog(this) != true) return;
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
            if (open.ShowDialog(this) != true) return;
            using var file = open.OpenFile();
            if (file.Length > 30000) { MeshNotice("Файл слишком большой для приглашения."); return; }
            using var reader = new StreamReader(file, Encoding.UTF8, true);
            var buffer = new char[30001];
            string value = new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length)).Trim();
            if (value.Length > 28000 || !(value.StartsWith("OG3.", StringComparison.Ordinal) ||
                value.StartsWith("GA3.", StringComparison.Ordinal))) { MeshNotice("Нужен код сети Orbit."); return; }
            field.Text = value;
            MeshNotice("");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { MeshNotice("Не удалось открыть файл."); }
    }
}
