using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

internal sealed partial class GroupNetworkWindow
{
    readonly StackPanel directory = new();
    (string Peer,RoomSignal Ad)? requestedRoom;

    void ShowDirectory()
    {
        meshBody.Children.Add(directory);
        RefreshDirectory();
    }

    internal void RefreshDirectory()
    {
        if (meshClosed) return;
        Host.SetNetworkBadge();
        if (directory.Parent==null) return;
        directory.Children.Clear();
        if (joining is {} flow)
        {
            var action=MeshButton("Отменить",()=>
            {
                if (joining!=flow || flow.Busy || flow.Ticket!=null) return;
                _=Host.SendSignal(flow.Peer,flow.Request with {Type="decline"});
                EndRequest(flow,"");
            });
            action.IsEnabled=!flow.Busy;
            directory.Children.Add(MeshTile(true,MeshActionLine(MeshStack(
                MeshText(flow.Request.Name,18,Text,true),MeshText(flow.Busy ? "Обмен приглашениями…" :
                    "Заявка отправлена. Ждём решения друга.",14,Muted)),MeshRow(action),545)));
            return;
        }
        foreach (var (peer,(request,_)) in applications)
        {
            if (!mesh.Admin || Host.NetworkPeerName(peer) is not {} contact) continue;
            var yes=MeshButton("Пригласить",()=>AnswerRequest(peer,request,true),true);
            yes.IsEnabled=CanJoin;
            directory.Children.Add(MeshTile(true,MeshActionLine(MeshStack(
                MeshText(contact+" хочет войти в сеть",17,Text,true),
                MeshText("Друг получит ваше приглашение и адреса подключения. Доступ откроется после сверки и вашего разрешения.",13,Muted)),
                MeshRow(yes,MeshButton("Отклонить",()=>AnswerRequest(peer,request,false))),710)));
        }

        if (mesh.Admin)
        {
            var visibility=MeshButton(advertising==null ? "Показывать друзьям" : "Скрыть сеть",
                ()=>PublishDirectory(advertising==null));
            var state=advertising!=null ? "Сеть видна друзьям" : "Только по приглашению";
            var details=advertising!=null
                ? "Друзья из «Чатов» видят название и могут запросить вход."
                : "Объявление выключено. Вы можете пригласить участника по коду или через бота.";
            var title=MeshText(state,15,Text,true);
            title.Margin=new Thickness(0,0,0,3);
            var note=MeshText(details,13,Muted);
            note.Margin=default;
            var identity=new DockPanel {VerticalAlignment=VerticalAlignment.Center,Children={
                MeshEmblem(advertising==null ? "\uE72E" : "\uE716",36,false),MeshStack(title,note)}};
            var tile=MeshTile(false,MeshActionLine(identity,MeshRow(visibility),625));
            tile.Padding=new Thickness(17,10,9,10);
            directory.Children.Add(tile);
        }

        var offers=Host.VisibleNetworks().Where(x=>!connectedNames.TryGetValue(x.Peer,out string? id)
            || !mesh.Members.Any(m=>m.ID==id && m.Linked) || mesh.Room!=x.Room.Room).ToArray();
        if (offers.Length==0) return;
        var list=MeshStack(MeshText("Сети друзей",18,Text,true));
        foreach (var (peer,ad) in offers)
        {
            var contact=Host.NetworkPeerName(peer);
            var icon=MeshEmblem("\uE968",40,false);
            var identity=new DockPanel {Children={icon,MeshStack(
                MeshText(ad.Name,16,Text,true),
                MeshText(contact+(ad.Internet ? "   ·   Через интернет" : "   ·   Локальная сеть"),13,Muted)) }};
            bool another=(mesh.Established && mesh.Room!=ad.Room) || SavedNetwork(ad.Room)!=null;
            var request=MeshButton(another?"Перейти":mesh.Established?"Связаться":"Запросить вход",()=>
            {
                if (another) { SwitchToRoom(ad.Room);return; }
                if (!CanJoin) { MeshNotice("Завершите текущее приглашение.");return; }
                if (mesh.Established && (mesh.Stun!="")!=ad.Internet)
                { MeshNotice("Выберите такой же способ подключения, как у друга, в настройках сети.");return; }
                requestedRoom=(peer,ad);
                MeshPage("request");
            },true);
            var row=MeshActionLine(identity,MeshRow(request),560);
            row.Margin=new Thickness(0,6,0,1);
            list.Children.Add(row);
        }
        directory.Children.Add(MeshTile(false,list));
    }

    static CheckBox NeighbourVisibility(bool enabled) => new()
    {
        Content = MeshText("Показывать моё имя и адрес Orbit другим участникам, чтобы они могли предложить связь через общего друга.", 14),
        IsChecked = enabled, Foreground = Text, Margin = new Thickness(0, 3, 0, 7)
    };

    bool CanIntroduce(string via, string ticket) => ticket.Length != 0 &&
        mesh.Members.Any(m => m.Linked && m.ID == via && m.Ticket == ticket);

    // Names from an introduction are untrusted hints. Both people approve
    // forwarding their endpoint data first, then verify the new pair in person.
    void ShowIntroductions(NetworkRoster roster)
    {
        foreach (var offer in roster.Offers)
        {
            if (!CanIntroduce(offer.Via, offer.Ticket)) continue;
            bool sameRoute = offer.Internet == (mesh.Stun != "");
            var connect = MeshButton("Принять", () =>
            {
                if (!CanJoin || !mesh.Offers.Contains(offer) || !CanIntroduce(offer.Via, offer.Ticket)) return;
                ManualMesh("bridge-answer", peer:offer.Peer, ticket:offer.Ticket, session:offer.Run);
            }, true);
            connect.IsEnabled = sameRoute && joining == null;
            var decline = MeshButton("Отклонить", () =>
            {
                if (mesh.Offers.Contains(offer)) ManualMesh("bridge-decline", peer:offer.Peer, ticket:offer.Ticket, session:offer.Run);
            });
            var detail = sameRoute
                ? $"Коды с вашими сетевыми адресами передаст {offer.ViaName}. После подключения сверьте код с новым собеседником лично."
                : "Способы подключения различаются. Откройте настройки сети и выберите «" +
                    (offer.Internet ? "Через интернет" : "Локальная сеть") + "».";
            meshBody.Children.Add(MeshTile(true, MeshActionLine(MeshStack(
                MeshText($"{offer.Alias} хочет связаться", 17, Text, true),
                MeshText(detail, 14, Muted)), MeshRow(connect, decline), 660)));
        }
    }

    void ShowRosterEntries(GroupStatus seen, NetworkRoster roster, bool incoming)
    {
        foreach (var entry in roster.Directory.Where(d=>d.Incoming==incoming))
        {
            void Send(string action)
            {
                bool Current() => !meshClosed && mesh.Room==seen.Room && mesh.Self==seen.Self &&
                    mesh.Directory.Contains(entry);
                if (!Current()) return;
                if (action!="directory-decline")
                {
                    if (!CanJoin) { MeshNotice("Сначала завершите текущее подключение."); return; }
                    var question=entry.Incoming ? "Принять запрос на чат" : "Запросить чат";
                    if (!MeshAsk($"{question} с «{entry.Label}»?\n\nАдминистратор передаст приглашение. После взаимного согласия только этот участник получит ваши имя и сетевой адрес для подключения. Затем сверьте код друг с другом. VPN останется выключенным.")) return;
                    if (!CanJoin) return;
                }
                if (Current()) ManualMesh(action,peer:entry.Handle,ticket:entry.Ticket,
                    session:action=="directory-request" ? "" : entry.Run);
                else MeshNotice("Запрос изменился. Откройте список участников ещё раз.");
            }
            var actions=MeshRow();
            string note;
            if (entry.Incoming)
            {
                note=entry.Online ? "Хочет начать чат   ·   Через администратора" : "Запрос на чат   ·   Сейчас не в сети";
                if (entry.Online) actions.Children.Add(MeshButton("Принять",()=>Send("directory-accept"),true));
                actions.Children.Add(MeshButton("Отклонить",()=>Send("directory-decline")));
            }
            else if (entry.Outgoing)
            {
                note="Запрос на чат отправлен   ·   Ждём ответа";
                actions.Children.Add(MeshButton("Отменить запрос",()=>Send("directory-decline")));
            }
            else if (!entry.Online) note="Не в сети   ·   Запросить чат можно, когда участник вернётся";
            else if (!entry.CanRequest) note="В сети   ·   Обменяйтесь кодами или попросите участника обновить Orbit";
            else
            {
                note="В сети   ·   Через администратора";
                actions.Children.Add(MeshButton("Запросить чат",()=>Send("directory-request"),true));
            }
            meshBody.Children.Add(MeshMember(new GroupMember { Name=entry.Label, Linked=entry.Online },note,actions,false));
        }
    }

    void ShowNetworkNeighbours(GroupStatus seen, NetworkRoster roster)
    {
        ShowRosterEntries(seen,roster,incoming:false);
        foreach (var hint in roster.Hints)
        {
            bool online = CanIntroduce(hint.Via, hint.Ticket);
            var actions = MeshRow();
            if (online) actions.Children.Add(MeshButton("Запросить чат", () =>
            {
                if (!CanJoin || !mesh.Hints.Contains(hint) || !CanIntroduce(hint.Via, hint.Ticket)) return;
                if (!MeshAsk($"Отправить приглашение участнику «{hint.Alias}»? Коды с вашими сетевыми адресами увидит и передаст {hint.ViaName}. После обмена сверьте код с новым собеседником лично.")) return;
                if (CanJoin && mesh.Hints.Contains(hint) && CanIntroduce(hint.Via, hint.Ticket))
                    ManualMesh("bridge-offer", peer:hint.ID, ticket:hint.Ticket);
            }, true));
            actions.Children.Add(MeshButton("Создать код", () =>
            {
                if (CanJoin && mesh.Hints.Contains(hint)) ManualMesh("offer", peer:hint.ID);
            }));
            var detail = online ? $"Общий друг   ·   {hint.ViaName}" : "Передайте код лично";
            var name=string.IsNullOrWhiteSpace(hint.Alias) ? "Участник сети" : hint.Alias;
            meshBody.Children.Add(MeshMember(new GroupMember { Name=name, Linked=online },detail,actions,false));
        }
        if (mesh.Share || !mesh.Members.Any(m=>m.Linked)) return;
        var title=MeshText("Через общих друзей",16,Text,true);
        title.Margin=new Thickness(0,0,0,3);
        var enable = MeshButton("Разрешить знакомства", () =>
        {
            if (!CanJoin || mesh.Share ||
                !MeshAsk("Разрешить участникам, с которыми вы на связи, передавать ваше имя и адрес Orbit другим людям в этой сети? Для каждого соединения потребуется отдельное подтверждение.")) return;
            if (CanJoin && seen.Room == mesh.Room && seen.Self == mesh.Self && !mesh.Share)
                ManualMesh("settings", alias:mesh.Alias, share:true, stun:mesh.Stun);
        });
        var note=MeshText("Общий друг сможет предложить связь с другими участниками. Для личного запроса через администратора это не требуется.",13,Muted);
        note.Margin=default;
        var tile=MeshTile(false,MeshActionLine(MeshStack(title,note),MeshRow(enable),650));
        tile.Padding=new Thickness(17,13,9,13);
        meshBody.Children.Add(tile);
    }

    void RequestForm()
    {
        if (requestedRoom is not {} room) return;
        var (peer,ad)=room;
        var form=MeshStack(MeshText(ad.Name,22,Text,true),
            MeshText(Host.NetworkPeerName(peer)??"Друг не в сети",14,OrbitPalette.Accent,true),
            MeshText("После одобрения Orbit обменяется кодами. Сверьте их с другом, затем выберите «Orbit Network» или «Полноценный VPN». Заявка не включает VPN.",14,Muted));
        var alias=mesh.Established ? null : MeshField(form,"Ваше имя в сети","Как вас увидит друг");
        var share=NeighbourVisibility(mesh.Share);
        if (!mesh.Established) form.Children.Add(share);
        TextBox? stun=null;
        if (ad.Internet)
        {
            if (!mesh.Established)
            {
                stun=MeshField(form,"Служба STUN на этом ПК","stun:имя:порт","stun:stun.l.google.com:19302");
                stun.MaxLength=270;
            }
            form.Children.Add(MeshText("Служба STUN увидит ваш IP и UDP-порт. Адреса подключения получит и друг.",13,Muted));
        }
        else form.Children.Add(MeshText("Друг получит ваши адреса в локальной сети.",13,Muted));
        var submit=MeshButton("Отправить заявку",async ()=>
        {
            if (!Host.VisibleNetworks().Contains((peer,ad)) || !CanJoin)
            { MeshNotice("Сеть больше не доступна. Вернитесь к списку и обновите его.");return; }
            await RequestAccess(peer,ad,alias?.Text.Trim()??mesh.Alias,stun?.Text.Trim()??mesh.Stun,share.IsChecked==true);
        },true);
        void Validate() => submit.IsEnabled=(alias==null || alias.Text.Trim().Length>0) &&
            (stun==null || stun.Text.Trim().Length>0);
        foreach (var field in new[]{alias,stun}) if (field!=null) field.TextChanged+=(_,_)=>Validate();
        Validate();
        meshFormEdited=()=>true;
        form.Children.Add(MeshRow(submit,MeshButton("Назад",()=>MeshPage("home"))));
        meshBody.Children.Add(NetworkIntro(MeshTile(false,form)));
    }
}
