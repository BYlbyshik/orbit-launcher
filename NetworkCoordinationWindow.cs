using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

internal sealed partial class GroupNetworkWindow
{
    NetworkCoordination? coordinator;
    Window? coordinationDialog;
    GroupStatus coordinationGroup=new();
    Action? refreshCoordination;

    NetworkCoordination Coordinator => coordinator ??= MakeCoordinator();

    partial void MeshUpdated(GroupStatus status)
    {
        coordinationGroup=status;
        Coordinator.Update(status);
        refreshCoordination?.Invoke();
    }

    partial void MeshManual(string action,string peer) => coordinator?.Manual(action,peer??"");

    partial void MeshStopped()
    {
        coordinator?.Dispose();
        coordinator=null;
        coordinationDialog?.Close();
    }

    partial void OpenNetworkCoordination()
    {
        if (coordinationDialog!=null) {coordinationDialog.Activate();return;}
        var control=Coordinator;
        var coordinationAccent=OrbitPalette.Accent;
        var area=SystemParameters.WorkArea;
        var dialog=coordinationDialog=new Window
        {
            Owner=Host,Title="Координация · Сеть Orbit", FontFamily=FontFamily,
            Width=Math.Min(area.Width,612),Height=Math.Min(area.Height,770),
            MinWidth=Math.Min(area.Width,390),MinHeight=Math.Min(area.Height,370),
            Background=MeshBackground,Foreground=Text,UseLayoutRounding=true,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false
        };
        dialog.SourceInitialized+=(_,_)=>Native.SetDarkTitle(dialog,!OrbitPalette.IsLight);
        dialog.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)]=ScrollbarStyle;
        var body=new StackPanel{Margin=new Thickness(19,18,16,15),MaxWidth=780};
        dialog.Content=new ScrollViewer{Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};

        TextBlock Line(Panel panel,string title,double size=13.5,bool bold=false,Brush? color=null)
        {
            var label=MeshText(title,size,color??Muted,bold);
            panel.Children.Add(label);
            return label;
        }
        StackPanel Card(out Border shell, bool primary=false)
        {
            var contents=new StackPanel();
            shell=MeshTile(primary,contents);
            body.Children.Add(shell);
            return contents;
        }
        Button ActionButton(Panel panel,string name,Action action,bool primary=false,bool danger=false)
        {
            var item=MeshButton(name,action,primary,danger);
            panel.Children.Add(item);
            return item;
        }
        var heading=new DockPanel { Margin=new Thickness(1,0,0,13) };
        heading.Children.Add(MeshEmblem("\uE72E",49));
        heading.Children.Add(MeshStack(Label("Координация",23,Text,true),Label("Сеть Orbit  ·  Telegram",13,Muted)));
        body.Children.Add(heading);
        var intro=Line(body,"Личные боты доставляют приглашения и помогают снова подключиться к знакомому ПК. Для чата по локальной сети боты не нужны.",14);
        intro.Margin=new Thickness(1,0,6,15);
        var settings=Card(out _,true);
        var status=Line(settings,control.Status,17,true,Text);
        var identity=Line(settings,"");
        identity.Margin=new Thickness(0,0,0,14);
        var tokenEdge=Chrome(ThemeTone.Edge,"#617D96BC");
        var tokenPanel=Panel(Chrome(ThemeTone.Inset,"#CD11182B"),14,new Thickness(1),tokenEdge);
        tokenPanel.Margin=new Thickness(0,0,3,7);
        var token=new PasswordBox
        {
            MinHeight=42,MaxLength=220,Padding=new Thickness(12,8,12,8),
            BorderThickness=default,Background=Brushes.Transparent,CaretBrush=coordinationAccent,
            SelectionBrush=Chrome(ThemeTone.Selected,"#BD5A77A2"),
            Foreground=Text,PasswordChar='●',FontSize=14,VerticalContentAlignment=VerticalAlignment.Center
        };
        AutomationProperties.SetName(token,"Токен бота из BotFather");
        Line(settings,"Токен отдельного бота из BotFather",13,true,Text);
        tokenPanel.Child=token;
        token.GotKeyboardFocus+=(_,_)=>tokenPanel.BorderBrush=coordinationAccent;
        token.LostKeyboardFocus+=(_,_)=>tokenPanel.BorderBrush=tokenEdge;
        settings.Children.Add(tokenPanel);
        var actions=new WrapPanel();
        settings.Children.Add(actions);
        var enable=ActionButton(actions,"Подключить",async ()=>
        {
            if (control.Busy) return;
            string secret=token.Password;
            token.Clear();
            if (control.Own!=null && secret.Length>0 &&
                MessageBox.Show(dialog,"При смене бота потребуется заново привязать участников. Продолжить?",
                    dialog.Title,MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
            await control.Enable(secret);
        },true);
        var off=ActionButton(actions,"Отключить",()=>{token.Clear();control.Disable(false);});
        var erase=ActionButton(actions,"Забыть бота",()=>
        {
            if (MessageBox.Show(dialog,"Удалить сохранённый токен и ключи координации с этого ПК?",
                dialog.Title,MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes)
            {token.Clear();control.Disable(true);}
        },danger:true);
        var autoTitle=MeshText("Запускать координацию вместе с Orbit",14);
        autoTitle.Margin=default;
        var auto=new CheckBox{Content=autoTitle,Foreground=Text,Margin=new Thickness(0,13,0,4)};
        AutomationProperties.SetName(auto,autoTitle.Text);
        auto.Click+=(_,_)=>control.SetStartup(auto.IsChecked==true);
        settings.Children.Add(auto);
        var note=Line(settings,"При подключении Orbit обращается к Telegram. Используйте отдельного бота для этого ПК. В обоих ботах включите Bot-to-Bot Communication Mode. Токен хранится в профиле Windows.");
        note.Margin=new Thickness(0,9,0,0);
        var renderVisit=VisitPanel(dialog,body,control,(ScrollViewer)dialog.Content);
        var peers=Card(out var peerCard);
        Line(peers,"Доверенные устройства",17,true,Text);
        Line(peers,"Нажмите «Привязать» на обоих ПК при прямом соединении. Вы разрешаете повторное соединение с этим участником без ручной сверки. Включение VPN остаётся отдельным действием.");
        var list=new StackPanel();
        peers.Children.Add(list);
        var privacy=Line(body,"Постоянные ключи передаются напрямую. Telegram видит ботов, время и объём обмена. Короткий текст можно отправить через бота отдельно по согласию. Звонки, файлы и трафик сети идут напрямую.");
        privacy.Margin=new Thickness(3,3,3,11);
        var close=ActionButton(body,"Готово",dialog.Close);
        close.HorizontalAlignment=HorizontalAlignment.Right;
        string? last=null;
        void Render()
        {
            var current=coordinationGroup;
            bool joined=!string.IsNullOrEmpty(current.Room)&&!string.IsNullOrEmpty(current.Self)&&!current.Joining;
            status.Text=control.Status;
            renderVisit();
            peerCard.Visibility=joined?Visibility.Visible:Visibility.Collapsed;
            identity.Text=control.Own is { } own ? "@"+own.Username+"  ·  "+(control.Connected?"на связи":"сохранён на этом ПК") :
                "Дополнительная функция · по умолчанию выключена";
            enable.IsEnabled=!current.Joining&&!control.Busy&&!control.Visiting;
            token.IsEnabled=enable.IsEnabled;
            off.IsEnabled=control.Enabled||control.Busy;
            erase.IsEnabled=!control.Busy;
            auto.IsChecked=control.Startup;
            auto.IsEnabled=control.Connected;
            var signature=string.Join("|",current.Members.Select(m=>m.ID+"/"+m.Ticket+"/"+m.Name+"/"+m.Linked+
                "/"+(m.Binding?.Length>0)+"/"+control.Peer(m.ID)?.Remote.Bot+"/"+control.Peer(m.ID)?.Paused+"/"+control.Waiting(m.ID)))
                +"/"+control.Connected;
            if (signature==last) return;
            last=signature;
            list.Children.Clear();
            if (current.Members.Length==0) Line(list,"В сети пока нет других устройств.");
            foreach(var member in current.Members)
            {
                var section=new StackPanel();
                var divider=Visuals.Panel(Brushes.Transparent,0,new Thickness(0,12,0,0),MeshRule);
                divider.BorderThickness=new Thickness(0,1,0,0);
                divider.Margin=new Thickness(0,8,0,3);
                divider.Child=section;
                list.Children.Add(divider);
                var binding=CoordinationBinding.Parse(member.Binding);
                var peer=control.Peer(member.ID);
                Line(section,member.Name+"  ·  "+member.Address,15,true,Text);
                string info=peer!=null ? "@"+peer.Remote.Username+(peer.Paused?" · на паузе":" · привязан") :
                    !member.Linked?"Нужно прямое соединение":
                    control.Waiting(member.ID)?"Ожидание согласия на втором ПК":
                    binding!=null?"Запрос от @"+binding.Username:"Согласие ещё не выдано";
                Line(section,info);
                var buttons=new WrapPanel();
                section.Children.Add(buttons);
                ActionButton(buttons,"Написать",()=>OpenNetworkText(member.ID));
                if (peer==null)
                {
                    var bind=ActionButton(buttons,"Привязать",async ()=>
                    {
                        if (!coordinationGroup.Members.Any(m=>m.Linked&&m.ID==member.ID&&m.Ticket==member.Ticket)) return;
                        await control.Bind(member.ID);
                    },true);
                    bind.IsEnabled=member.Linked&&control.Connected&&!control.Waiting(member.ID);
                }
                else
                {
                    if (peer.Paused) ActionButton(buttons,"Возобновить",()=>control.Resume(member.ID),true).IsEnabled=control.Connected;
                    else ActionButton(buttons,"Пауза",()=>control.Manual("disconnect",member.ID));
                    ActionButton(buttons,"Отвязать",()=>control.Forget(member.ID),danger:true);
                }
            }
        }
        control.Changed+=Render;
        refreshCoordination=Render;
        try {Render();dialog.ShowDialog();}
        finally
        {
            token.Clear();
            control.Changed-=Render;
            refreshCoordination=null;
            coordinationDialog=null;
        }
    }
}
