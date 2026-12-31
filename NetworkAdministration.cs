using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

internal sealed partial class GroupNetworkWindow
{
    static string DeviceTag(string id) => id[..Math.Min(id.Length,8)].ToUpperInvariant();
    void RecoverMember(GroupStatus seen, GroupMember member, string? incoming=null)
    {
        bool Valid() => !meshClosed && mesh.Room==seen.Room && mesh.Self==seen.Self && !manualBusy &&
            !mesh.Revoked && !mesh.NeedsApproval && joining==null && coordinator?.Visiting!=true &&
            mesh.Members.Any(m=>m.ID==member.ID && m.Approved && m.Ticket==member.Ticket) &&
            (mesh.Pending==null || !mesh.Pending.Coordinated && IsReturning(mesh.Pending.Ticket) && mesh.Pending.Peer==member.ID);
        if (mesh.Pending is {Coordinated:true})
        { MeshNotice("Сервер уже восстанавливает связь. Для ручного обмена приостановите автосвязь."); return; }
        if (!Valid()) { MeshNotice("Обновите список участников или завершите текущий обмен кодами."); return; }
        var area=SystemParameters.WorkArea;
        var dialog=new Window
        {
            Owner=Host, Title="Код восстановления · Orbit", FontFamily=FontFamily,
            Width=Math.Min(area.Width,550), MaxHeight=area.Height, SizeToContent=SizeToContent.Height,
            MinWidth=Math.Min(area.Width,340), Background=MeshBackground, Foreground=Text,
            WindowStartupLocation=WindowStartupLocation.CenterOwner, ShowInTaskbar=false, UseLayoutRounding=true
        };
        dialog.SourceInitialized+=(_,_)=>Native.SetDarkTitle(dialog,!OrbitPalette.IsLight);
        var body=MeshStack(MeshText(seen.Name+"   /   "+DeviceTag(member.ID),13,OrbitPalette.Accent,true),
            MeshText("Восстановить связь с «"+member.Name+"»",21,Text,true),
            MeshText("Сеть, адреса и права останутся прежними. Действующий канал сменится только после подтверждения с обеих сторон. В этот момент звонок или передача файла могут прерваться.",14,Muted));
        body.Margin=new Thickness(22);
        if (mesh.Pending!=null) body.Children.Add(MeshText("Ручной обмен остановит текущую автоматическую попытку.",13,OrbitPalette.Accent));
        dialog.Content=new ScrollViewer{Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        string? code=null;
        void Submit(string value) { code=value; dialog.DialogResult=true; }
        var create=MeshButton("Создать код восстановления",()=>Submit(""),true);
        body.Children.Add(MeshRow(create));
        var field=MeshField(body,"Или введите код этого участника","Вставьте код OG3.…",code:true);
        var answer=MeshButton("Подготовить ответ",()=>Submit(field.Text),true);
        var note=MeshText("",13,Muted);
        void Validate()
        {
            bool empty=string.IsNullOrWhiteSpace(field.Text);
            var card=empty?null:ReadInvite(field.Text);
            create.IsEnabled=empty;
            answer.IsEnabled=card is {} c && c.Room==seen.Room && c.Target==seen.Self && c.Sender==member.ID;
            note.Text=empty?"Код можно передать лично. Telegram для восстановления не нужен.":
                answer.IsEnabled?"Перед подключением сверьте код с другом.":"Нужен адресный код OG3 от этого участника для вашего устройства в этой сети.";
        }
        field.TextChanged+=(_,_)=>Validate();
        field.Text=incoming??"";
        Validate();
        body.Children.Add(note);
        var close=MeshButton("Отмена",dialog.Close);
        close.IsCancel=true;
        body.Children.Add(MeshRow(answer,MeshButton("Открыть TXT",()=>LoadMesh(field)),close));
        if (dialog.ShowDialog()!=true || code==null) return;
        if (!Valid()) { MeshNotice("Соединение изменилось. Откройте карточку участника ещё раз.");return; }
        ManualMesh("recover",code,member.ID,member.Ticket);
    }
    static FrameworkElement NetworkHeading(GroupStatus s)
    {
        var tag = Panel(MeshControl, 9);
        tag.Padding = new Thickness(10, 4, 10, 4);
        tag.Margin = new Thickness(0, 0, 9, 0);
        tag.Child = Label(s.Admin ? "Администратор" : s.NeedsApproval ? "Нужна сверка" : "Участник",
            12.5, OrbitPalette.Accent, true);
        var detail = MeshText(s.Alias + "   ·   Мой ID " + DeviceTag(s.Self), 13, Muted);
        detail.VerticalAlignment = VerticalAlignment.Center;
        detail.Margin = default;
        var overview = MeshStack(MeshText(s.Name, 23, Text, true), MeshRow(tag, detail));
        return new DockPanel { Children = { MeshEmblem(s.Admin ? "\uEA18" : "\uE968", 52), overview } };
    }

    void ShowRevocation(GroupStatus s)
    {
        meshBody.Children.Add(MeshTile(true,
            MeshText(s.Name, 22, Text, true),
            MeshText("Администратор исключил этот ПК из сети", 17, Text, true),
            MeshText("Соединения этой сети закрыты. Личные чаты остаются в Orbit. Для повторного входа запросите новое приглашение у администратора.", 14, Muted),
            MeshRow(MeshButton("Удалить профиль сети", () => LeaveProfile(s), danger:true))));
    }

    void LeaveProfile(GroupStatus s)
    {
        var consequence = s.Admin
            ? "Вы потеряете ключ администратора и возможность менять состав сети. У остальных сохранятся подтверждённые соединения. Чтобы просто уйти офлайн, нажмите «Отключиться»."
            : "Удалятся адрес этого ПК и настройки подключений к сети. История личных чатов останется в Orbit.";
        if (MeshAsk($"Удалить с этого ПК профиль сети «{s.Name}»?\n\n{consequence}") &&
            mesh.Room == s.Room && mesh.Self == s.Self) ManualMesh("leave");
    }

    void MembershipPanel(GroupStatus s)
    {
        if (s.NeedsApproval)
        {
            var actions = MeshRow(MeshButton("Ввести код", () => MeshPage("join"), true));
            if (!string.IsNullOrEmpty(s.OwnerID))
                actions.Children.Add(MeshButton("Получить код для администратора", () => ManualMesh("offer", peer:s.OwnerID)));
            meshBody.Children.Add(MeshTile(true,
                MeshText("Подтвердите участие после обновления", 17, Text, true),
                MeshText("Обновите оба компьютера. Обменяйтесь кодами с создателем этой сети и сверьте цифры. Сохраните текущий профиль, чтобы оставить свой адрес.", 14, Muted), actions));
            return;
        }

        var roster=new NetworkRoster(s);
        if (s.Pending==null)
        {
            ShowIntroductions(roster);
            ShowDirectory();
        }
        if (joining is {Ticket:null}) return;

        var controls = MeshRow();
        if (s.Admin)
        {
            var menu = new ContextMenu();
            var invite = MeshButton("Добавить участника", () => menu.IsOpen=true, true);
            menu.PlacementTarget = invite;
            OrbitSession.AddMenu(menu, "Создать приглашение", PrepareInvitation);
            OrbitSession.AddMenu(menu, "Через бота…", () => { openBotInvite=true; TelegramSettings(); });
            OrbitSession.AddMenu(menu, "Ввести код сети", () => MeshPage("join"));
            controls.Children.Add(invite);
        }
        else
        {
            var connect = MeshButton("Код для участника", () => ManualMesh("offer-member"));
            connect.ToolTip = "Только для уже принятых участников этой сети. Администратор может быть офлайн.";
            controls.Children.Add(connect);
        }

        var people = roster.People;
        var owner = people.FirstOrDefault(m=>m.Founder);
        var role = s.Admin ? "Вы управляете составом сети. Каждый сам выбирает, кому открыть VPN."
            : owner?.Recovering == true ? "Восстанавливаем связь с администратором…"
            : owner?.Linked == true ? "Администратор в сети. Доступ к своему ПК настраиваете только вы."
            : "Администратор не на связи. Подтверждённые соединения между участниками продолжают работать.";
        var title = MeshActionLine(MeshStack(MeshText($"Участники   ·   {roster.Count}", 18, Text, true),
            MeshText(role, 13, Muted)), controls, 620);
        title.Margin = new Thickness(6,5,0,8);
        meshBody.Children.Add(title);
        if (roster.Count==1)
            meshBody.Children.Add(MeshTile(false, MeshText(s.Admin ? "Пока здесь только вы. Отправьте другу приглашение или примите заявку."
                : "Обменяйтесь кодами подключения с другим участником.",14,Muted)));
        var repeated=people.GroupBy(m=>m.Name.Trim(),StringComparer.OrdinalIgnoreCase)
            .Where(group=>group.Count()>1).Select(group=>group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (repeated.Count>0)
            meshBody.Children.Add(MeshTile(false,MeshText("Есть устройства с одинаковыми именами",15,Text,true),
                MeshText("Сравните ID под именем со строкой «Мой ID» у друга. Старая запись не получит доступ новой. Забыть соединение на этом ПК можно через «•••».",13,Muted)));
        if (joining==null) ShowRosterEntries(s,roster,incoming:true);
        foreach (var item in people)
        {
            bool forgotten = !s.Members.Any(m=>m.ID==item.ID);
            string note = forgotten ? "Участие сохранено   ·   На этом ПК связь удалена" :
                !item.Approved ? "Требуется повторная сверка" :
                !item.Linked ? item.Allowed ? "Не в сети   ·   VPN разрешён" : "Не в сети   ·   Без VPN" :
                item.Recovering ? "Восстанавливаем связь…" :
                item.Active ? "На связи" : !item.Allowed ? "На связи без VPN" :
                !s.Active ? "VPN разрешён" :
                !item.Remote ? "Ждём VPN друга" : "Подключаем VPN…";
            bool request=!forgotten && NetworkRoster.IncomingVPN(item);
            if (request) note="Запрашивает доступ к этому ПК по VPN";
            else if (item.Linked && !item.Recovering && item.Approved && item.CanRequestVPN && !item.Active)
                note += item.VPNRequested ? "   ·   Ждём ответа на запрос VPN" : item.VPNReply switch
                {
                    "accepted" => item.Allowed ? "   ·   Друг разрешил VPN" : "   ·   Друг разрешил VPN. Ваш доступ ещё закрыт",
                    "declined" => "   ·   Друг отклонил запрос VPN",
                    "expired" => "   ·   Срок запроса VPN истёк",
                    _ => ""
                };
            if (repeated.Contains(item.Name.Trim())) note = "ID " + DeviceTag(item.ID) + "   ·   " + note;
            if (HasBindingRequest(item)) note += "   ·   Запрос привязки";
            else if (item.Approved && ReconnectPaused(item.ID))
                note += "   ·   Автосвязь на паузе";
            else if (item.Approved && SharedServer!="")
                note += coordinator?.Connected==true && coordinator.Peer(item.ID)!=null
                    ? "   ·   Сервер и Telegram" : "   ·   Сервер";
            else if (item.Approved && coordinator?.Peer(item.ID)!=null)
                note += !coordinator.Connected ? "   ·   "+coordinator.BotSummary :
                    item.Linked ? "   ·   Автосвязь" : "   ·   Восстанавливаем связь";
            else if (coordinator?.Waiting(item.ID)==true) note += "   ·   Ждём согласия";
            else if (!forgotten && item.Approved)
                note += LocalPause(item.ID) ? "   ·   Автосвязь на паузе" :
                    item.Linked ? "   ·   Запомнен" :
                    ReturnContact(item.ID,false)!=null ? "   ·   Ждём локальный чат" : "";
            var actions = MeshRow();
            if (!forgotten && item.Approved)
            {
                actions.Children.Add(MeshChatButton(item.ID));
                if (request)
                {
                    actions.Children.Add(MeshButton("Принять VPN",()=>RespondVPN(s,item,true),true));
                    actions.Children.Add(MeshButton("Отклонить",()=>RespondVPN(s,item,false)));
                }
                else if (item.Linked && !item.Recovering && item.CanRequestVPN && !item.Active &&
                         !item.VPNRequested && item.VPNReply!="accepted")
                {
                    var ask=MeshButton("Запросить VPN",()=>
                    {
                        if (mesh.Room==s.Room && mesh.Self==s.Self)
                            ManualMesh("vpn-request",peer:item.ID,ticket:item.Ticket);
                    });
                    ask.ToolTip="Попросить участника открыть доступ к его устройству. Ваши разрешения не изменятся. Запрос действует две минуты.";
                    actions.Children.Add(ask);
                }
                var access = MeshButton(item.Allowed ? "Закрыть VPN" : "Разрешить VPN", () =>
                {
                    if (!item.Allowed && !MeshAsk($"Разрешить «{item.Name}» доступ к сетевым службам этого ПК, когда оба VPN включены?")) return;
                    if (mesh.Room==s.Room) ManualMesh(item.Allowed ? "vpn-off" : "vpn-on",peer:item.ID,ticket:item.Ticket);
                });
                access.ToolTip = "Только доступ к этому ПК. Чаты, звонки и связи остальных участников сохранятся.";
                if (!request || item.Allowed) actions.Children.Add(access);
            }
            if (HasBindingRequest(item)) actions.Children.Add(MeshButton("Привязка",()=>TelegramSettings(),true));
            if (!item.Linked)
            {
                if (item.Approved && ReconnectPaused(item.ID))
                    actions.Children.Add(MeshButton("Возобновить",()=>SetReconnectPause(item.ID,false)));
                else if (item.Approved && coordinator?.Peer(item.ID) is { } paired && coordinator.Connected)
                {
                    actions.Children.Add(MeshButton("Повторить",()=>
                    {
                        if (Coordinator.Peer(item.ID) is {Paused:false} current && current==paired)
                            SetReconnectPause(item.ID,false);
                    }));
                }
                else actions.Children.Add(MeshButton("Связаться", () => ManualMesh("offer",peer:item.ID)));
            }
            var details = new ContextMenu();
            if (!forgotten && item.Approved)
            {
                OrbitSession.AddMenu(details,"Код восстановления…",()=>RecoverMember(s,item));
                bool paused=ReconnectPaused(item.ID);
                OrbitSession.AddMenu(details,paused?"Возобновить автосвязь":"Приостановить автосвязь",
                    ()=>SetReconnectPause(item.ID,!paused));
                OrbitSession.AddMenu(details,"Настроить автосвязь…",OpenNetworkCoordination);
            }
            if (item.Active) OrbitSession.AddMenu(details,"Копировать IP",()=>CopyMesh(item.Address));
            if (item.Linked) OrbitSession.AddMenu(details,"Разорвать моё соединение",()=>
                ManualMesh("disconnect",peer:item.ID,ticket:item.Ticket));
            if (!forgotten) OrbitSession.AddMenu(details,"Забыть на этом ПК…",()=>
            {
                if (MeshAsk($"Удалить соединение с «{item.Name}» только на этом ПК? Участие в сети и связи остальных сохранятся.") &&
                    mesh.Room==s.Room) ManualMesh("forget",peer:item.ID,ticket:item.Ticket);
            });
            if (s.Admin && item.CanRevoke && !item.Founder)
                OrbitSession.AddMenu(details,"Исключить из сети…",()=>
                {
                    if (MeshAsk($"Исключить «{item.Name}» из сети «{s.Name}»?\n\nЭтот ПК разорвёт соединение сразу. Остальные применят решение, когда получат обновление состава сети.") &&
                        mesh.Room==s.Room && mesh.Self==s.Self)
                        ManualMesh("revoke-member",peer:item.ID,ticket:item.Ticket);
                });
            if (details.Items.Count>0)
            {
                var more = MeshButton("•••",()=>details.IsOpen=true);
                more.ToolTip = "Действия с участником";
                more.ContextMenu = details;
                details.PlacementTarget = more;
                actions.Children.Add(more);
            }
            meshBody.Children.Add(MeshMember(item,note,actions,!forgotten && item.Approved && item.Linked));
        }
        if (s.Pending==null && joining==null) ShowNetworkNeighbours(s,roster);
    }

    void RespondVPN(GroupStatus seen, GroupMember member, bool accept)
    {
        if (accept && !MeshAsk($"Разрешить «{member.Name}» (ID {DeviceTag(member.ID)}) доступ к сетевым службам этого ПК?\n\nРазрешение сохранится только для этого участника. Доступ заработает, когда оба разрешат и включат VPN. Отозвать разрешение можно кнопкой «Закрыть VPN»."))
            return;
        if (mesh.Room==seen.Room && mesh.Self==seen.Self)
            ManualMesh(accept ? "vpn-accept" : "vpn-decline",peer:member.ID,ticket:member.Ticket,session:member.VPNRequest);
    }
}
