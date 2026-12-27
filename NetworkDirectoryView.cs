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
            if (Host.NetworkPeerName(peer) is not {} contact) continue;
            var yes=MeshButton("Пригласить",()=>AnswerRequest(peer,request,true),true);
            yes.IsEnabled=CanJoin;
            directory.Children.Add(MeshTile(true,MeshActionLine(MeshStack(
                MeshText(contact+" хочет войти в сеть",17,Text,true),
                MeshText("Друг получит ваше приглашение и адреса подключения. Доступ откроется после сверки и вашего разрешения.",13,Muted)),
                MeshRow(yes,MeshButton("Отклонить",()=>AnswerRequest(peer,request,false))),710)));
        }

        if (mesh.Established)
        {
            var visibility=MeshButton(advertising==null ? "Показывать друзьям" : "Скрыть сеть",
                ()=>PublishDirectory(advertising==null));
            var state=advertising!=null ? "Сеть видна друзьям" : "Только по приглашению";
            var details=advertising!=null
                ? "Контакты в сети и собеседник по прямой связи видят название и могут подать заявку."
                : "Объявление выключено. Вы можете пригласить участника по коду или через бота.";
            directory.Children.Add(MeshTile(false,MeshActionLine(
                MeshStack(MeshText(state,16,Text,true),MeshText(details,13,Muted)),MeshRow(visibility),625)));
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
            bool another=(mesh.Established && mesh.Room!=ad.Room) ||
                Host.NetworkPreferences.Networks.Any(x=>x.Key!=Host.NetworkPreferences.ActiveNetwork && x.Value?.Room==ad.Room);
            var request=MeshButton(another?"Перейти":mesh.Established?"Связаться":"Запросить вход",()=>
            {
                if (another) { SwitchToRoom(ad.Room);return; }
                if (!CanJoin) { MeshNotice("Завершите текущее приглашение.");return; }
                if (mesh.Established && (mesh.Stun!="")!=ad.Internet)
                { MeshNotice("Режимы не совпадают. Откройте настройки сети и выберите режим друга.");return; }
                requestedRoom=(peer,ad);
                MeshPage("request");
            },true);
            var row=MeshActionLine(identity,MeshRow(request),560);
            row.Margin=new Thickness(0,6,0,1);
            list.Children.Add(row);
        }
        directory.Children.Add(MeshTile(false,list));
    }

    void RequestForm()
    {
        if (requestedRoom is not {} room) return;
        var (peer,ad)=room;
        var form=MeshStack(MeshText(ad.Name,22,Text,true),
            MeshText(Host.NetworkPeerName(peer)??"Друг не в сети",14,OrbitPalette.Accent,true),
            MeshText("После одобрения Orbit обменяется кодами подключения. Затем вы оба сверите код и выберете режим доступа. Заявка не включает VPN.",14,Muted));
        var alias=mesh.Established ? null : MeshField(form,"Ваше имя в сети","Как вас увидит друг");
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
            await RequestAccess(peer,ad,alias?.Text.Trim()??mesh.Alias,stun?.Text.Trim()??mesh.Stun);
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
