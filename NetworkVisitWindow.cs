using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

internal sealed partial class GroupNetworkWindow
{
    string? lastInvitation;
    NetworkCoordination MakeCoordinator()
    {
        var control=new NetworkCoordination(
            (action,code,peer,ticket,session) => MeshCommand(action,code:code,peer:peer,ticket:ticket,session:session),
            NetworkSlot.Folder(Host.NetworkPreferences.ActiveNetwork))
        {
            JoinVisit=(code,alias,stun)=>MeshCommand("answer",code:code,alias:alias,stun:stun),
            PreferLocal=PreferLocalRoute,
            ServerEnabled=()=>SharedServer!="",
            ManualFlow=()=>manualBusy || IsVisible && meshPage!="home"
        };
        control.TextChanged+=member=>
        {
            if (meshClosed||coordinator!=control) return;
            Host.InboxChanged();
            if (member.Length==0)
            {
                foreach (var id in meshChatButtons.Keys) RefreshChatLabel(id);
            }
            else { RefreshChatLabel(member); ImportRoomText(member); }
        };
        control.IncomingVisit+=()=>Dispatcher.InvokeAsync(()=>
        {
            if (meshClosed||control!=coordinator||control.Invitation==null||coordinationDialog!=null) return;
            Host.NetworkInvite(true);
        });
        control.Changed+=()=>
        {
            if (meshClosed||control!=coordinator || lastInvitation==control.Invitation) return;
            lastInvitation=control.Invitation;
            Host.NetworkInvite(lastInvitation != null);
            drawnPage="";
            if (IsVisible) DrawMesh();
        };
        return control;
    }

    Action VisitPanel(Window dialog,StackPanel body,NetworkCoordination control,ScrollViewer scroll)
    {
        var incoming=MeshStack();
        var caption=MeshText("",17,OrbitPalette.Accent,true);
        incoming.Children.Add(caption);
        incoming.Children.Add(MeshText("После принятия начнётся прямое подключение. Сверьте коды и подтвердите доступ на обоих ПК. Orbit запомнит пару для автоматического восстановления до выхода из сети или отвязки.",14,Muted));
        var guestFields=MeshStack();
        incoming.Children.Add(guestFields);
        var alias=MeshField(guestFields,"Ваше имя в сети","Как вас увидят другие");
        var stunFields=MeshStack();
        guestFields.Children.Add(stunFields);
        var stun=MeshField(stunFields,"Ваша служба STUN","stun:имя:порт");
        stun.MaxLength=280;
        stunFields.Children.Add(MeshText("Для этой сети нужен STUN. Используйте доверенную службу, её оператор увидит ваш IP.",13,Muted));
        incoming.Children.Add(MeshRow(MeshButton("Принять",async ()=>
        {
            await control.AcceptVisit(alias.Text,stun.Text);
            if (coordinationGroup.Pending!=null) dialog.Close();
        },true),MeshButton("Отклонить",async ()=>await control.DeclineVisit())));
        var prompt=MeshTile(true,incoming);
        body.Children.Add(prompt);
        var id=MeshText("",15,OrbitPalette.Accent,true);
        var copyId=MeshButton("Копировать ID",()=>
        {
            if (control.Own is not {} own) return;
            try {Clipboard.SetText(own.Id.ToString());id.Text="ID скопирован";}
            catch (System.Runtime.InteropServices.ExternalException) {id.Text="Скопируйте ID вручную  ·  "+own.Id;}
        });
        var ownerInfo=MeshStack(MeshText("Отправьте другу числовой ID своего бота. Когда друг пришлёт одноразовый контакт, вставьте его сюда.",14,Muted),MeshRow(id,copyId));
        var contact=MeshStack(MeshText("Первое подключение через Telegram",17,Text,true));
        var form=MeshStack();
        contact.Children.Add(form);
        form.Children.Add(MeshText("Попросите у администратора ID его бота. Введите только цифры, скопируйте одноразовый контакт и передайте его администратору лично.",14,Muted));
        var sender=MeshField(form,"Кто вас приглашает","Числовой ID бота друга");
        form.Children.Add(MeshRow(MeshButton("Скопировать одноразовый контакт",()=>
        {
            if (!long.TryParse(sender.Text.Trim(),out var number)) {sender.Focus();return;}
            var code=control.IssueContact(number);
            if (code=="") return;
            try {Clipboard.SetText(code);sender.Clear();}
            catch (System.Runtime.InteropServices.ExternalException)
            {
                control.StopVisit(false);
                MessageBox.Show(dialog,"Буфер обмена недоступен. Создайте контакт ещё раз.");
                refreshCoordination?.Invoke();
            }
        })));
        form.Children.Add(MeshText("Код содержит временные ключи и действует 10 минут. Никому больше его не показывайте. После отправки очистите буфер обмена.",13,Muted));
        var inviteBox=MeshStack(ownerInfo);
        contact.Children.Add(inviteBox);
        var receiver=MeshField(inviteBox,"Пригласить в мою сеть","Вставьте полученный код OC1.…",code:true);
        receiver.MaxLength=1024;
        inviteBox.Children.Add(MeshRow(MeshButton("Отправить приглашение",async ()=>
        {
            if (MessageBox.Show(dialog,"После первой сверки и взаимного разрешения Orbit будет снова подключаться к этому ПК автоматически. Пригласить?",
                dialog.Title,MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
            var code=receiver.Text;
            receiver.Clear();
            await control.InviteContact(code);
            if (coordinationGroup.Pending!=null) dialog.Close();
        },true)));
        var cancel=MeshButton("Отменить ожидание",async ()=>await control.DeclineVisit());
        contact.Children.Add(cancel);
        var card=MeshTile(false,contact);
        bool expanded=openBotInvite;
        openBotInvite=false;
        bool shown=false;
        Button reveal=null!;
        reveal=MeshButton("Первое подключение через Telegram",()=>
        {
            expanded=!expanded;
            RenderVisit();
            if (expanded) card.BringIntoView();
        });
        body.Children.Add(reveal);
        body.Children.Add(card);
        void RenderVisit()
        {
            bool show=control.Invitation!=null;
            caption.Text=control.Invitation??"";
            prompt.Visibility=show?Visibility.Visible:Visibility.Collapsed;
            guestFields.Visibility=coordinationGroup.Established?Visibility.Collapsed:Visibility.Visible;
            stunFields.Visibility=control.InvitationStun?Visibility.Visible:Visibility.Collapsed;
            bool available=control.Connected && !show && !coordinationGroup.Revoked &&
                (!coordinationGroup.Established || coordinationGroup.Admin || control.Visiting);
            reveal.Visibility=available && !control.Visiting ? Visibility.Visible:Visibility.Collapsed;
            card.Visibility=available && (control.Visiting || expanded) ? Visibility.Visible:Visibility.Collapsed;
            id.Text="ID моего бота   "+control.Own?.Id;
            form.Visibility=control.Visiting || coordinationGroup.Admin ? Visibility.Collapsed:Visibility.Visible;
            inviteBox.Visibility=coordinationGroup.Admin&&!control.Visiting?Visibility.Visible:Visibility.Collapsed;
            cancel.Visibility=control.Visiting?Visibility.Visible:Visibility.Collapsed;
            if (show&&!shown) scroll.Dispatcher.InvokeAsync(()=>prompt.BringIntoView());
            shown=show;
        }
        return RenderVisit;
    }
}
