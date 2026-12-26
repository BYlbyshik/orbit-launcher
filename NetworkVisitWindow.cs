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
            Path.Combine(Catalog.Data,"group-network"))
        {
            JoinVisit=(code,alias,stun)=>MeshCommand("answer",code:code,alias:alias,stun:stun)
        };
        control.TextChanged+=member=>
        {
            if (meshClosed||coordinator!=control) return;
            if (member.Length==0)
            {
                foreach (var id in meshChatButtons.Keys) RefreshChatLabel(id);
            }
            else RefreshChatLabel(member);
        };
        control.IncomingVisit+=()=>Dispatcher.InvokeAsync(()=>
        {
            if (meshClosed||control!=coordinator||control.Invitation==null||coordinationDialog!=null) return;
            if (!IsVisible)
            {
                ShowActivated=false;
                Show();
                ShowActivated=true;
            }
            if (WindowState==WindowState.Minimized) WindowState=WindowState.Normal;
            MeshPage("home");
        });
        control.Changed+=()=>
        {
            if (meshClosed||control!=coordinator || lastInvitation==control.Invitation) return;
            lastInvitation=control.Invitation;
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
        var contact=MeshStack(MeshText("Первое знакомство",17,Text,true),id);
        var form=MeshStack();
        contact.Children.Add(form);
        form.Children.Add(MeshText("Создатель сети передаёт другу числовой ID своего бота. Друг вводит его ниже и отправляет полученный код лично создателю.",14,Muted));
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
        var inviteBox=MeshStack();
        form.Children.Add(inviteBox);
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
        body.Children.Add(card);
        bool shown=false;
        void RenderVisit()
        {
            bool show=control.Invitation!=null;
            caption.Text=control.Invitation??"";
            prompt.Visibility=show?Visibility.Visible:Visibility.Collapsed;
            guestFields.Visibility=coordinationGroup.Established?Visibility.Collapsed:Visibility.Visible;
            stunFields.Visibility=control.InvitationStun?Visibility.Visible:Visibility.Collapsed;
            card.Visibility=control.Connected&&!show?Visibility.Visible:Visibility.Collapsed;
            id.Text="ID моего бота   "+control.Own?.Id;
            form.Visibility=control.Visiting?Visibility.Collapsed:Visibility.Visible;
            inviteBox.Visibility=coordinationGroup.Established?Visibility.Visible:Visibility.Collapsed;
            cancel.Visibility=control.Visiting?Visibility.Visible:Visibility.Collapsed;
            if (show&&!shown) scroll.Dispatcher.InvokeAsync(()=>prompt.BringIntoView());
            shown=show;
        }
        return RenderVisit;
    }
}
