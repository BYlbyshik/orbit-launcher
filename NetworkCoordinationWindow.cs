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
            Owner=this,Title="Координация · Сеть Orbit", FontFamily=FontFamily,
            Width=Math.Min(area.Width,580),Height=Math.Min(area.Height,740),
            MinWidth=Math.Min(area.Width,390),MinHeight=Math.Min(area.Height,370),
            Background=Chrome(ThemeTone.Window,"#161421"),Foreground=Text,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false
        };
        dialog.SourceInitialized+=(_,_)=>Native.SetDarkTitle(dialog,!OrbitPalette.IsLight);
        var body=new StackPanel{Margin=new Thickness(22,18,22,22)};
        dialog.Content=new ScrollViewer{Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};

        TextBlock Line(Panel panel,string title,double size=12,bool bold=false,Brush? color=null)
        {
            var label=Visuals.Label(title,size,color??Muted,bold);
            label.TextWrapping=TextWrapping.Wrap;
            label.Margin=new Thickness(0,0,0,7);
            panel.Children.Add(label);
            return label;
        }
        StackPanel Card()
        {
            var shell=Visuals.Panel(Chrome(ThemeTone.Inset,"#713E5272"),16,new Thickness(16),Chrome(ThemeTone.Edge,"#43547090"));
            shell.Margin=new Thickness(0,9,0,2);
            var contents=new StackPanel();
            shell.Child=contents;
            body.Children.Add(shell);
            return contents;
        }
        Button ActionButton(Panel panel,string name,Action action,bool primary=false)
        {
            var item=Visuals.Button(Visuals.Label(name,12,primary?coordinationAccent:Text,true),action,
                primary?Chrome(ThemeTone.Selected,"#92485D80"):Chrome(ThemeTone.Control,"#50476285"),new Thickness(13,9,13,9));
            item.Margin=new Thickness(0,5,7,2);
            AutomationProperties.SetName(item,name);
            panel.Children.Add(item);
            return item;
        }
        Line(body,"СЕТЬ ORBIT    /    TELEGRAM",11,true,coordinationAccent);
        Line(body,"Координация",26,true,Text);
        Line(body,"Личные боты доставляют приглашения и помогают найти знакомый ПК после перерыва. Для обычного чата в локалке они не нужны.",13);
        var settings=Card();
        var status=Line(settings,control.Status,14,true,coordinationAccent);
        var identity=Line(settings,"");
        var token=new PasswordBox
        {
            MinHeight=41,MaxLength=220,Padding=new Thickness(10,8,10,8),
            BorderBrush=Chrome(ThemeTone.Edge,"#5F647797"),Background=Chrome(ThemeTone.Window,"#161421"),
            Foreground=Text,PasswordChar='●',FontSize=14,VerticalContentAlignment=VerticalAlignment.Center
        };
        AutomationProperties.SetName(token,"Токен бота из BotFather");
        Line(settings,"Токен отдельного бота из BotFather",12,true,Text);
        settings.Children.Add(token);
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
        });
        var auto=new CheckBox{Content="Запускать координацию вместе с Orbit",Foreground=Text,
            Padding=new Thickness(5,0,0,0),Margin=new Thickness(0,13,0,6)};
        auto.Click+=(_,_)=>control.SetStartup(auto.IsChecked==true);
        settings.Children.Add(auto);
        var note=Line(settings,"При подключении Orbit обращается к Telegram. Используйте отдельного бота для этого ПК. В обоих ботах включите Bot-to-Bot Communication Mode. Токен хранится в профиле Windows.");
        note.Margin=new Thickness(0,9,0,0);
        var renderVisit=VisitPanel(dialog,body,control,(ScrollViewer)dialog.Content);
        var peers=Card();
        Line(peers,"Доверенные устройства",16,true,Text);
        Line(peers,"Нажмите «Привязать» на обоих ПК при прямом соединении. Вы разрешаете повторное соединение с этим участником без ручной сверки. Включение VPN остаётся отдельным действием.");
        var list=new StackPanel();
        peers.Children.Add(list);
        var privacy=Line(body,"Постоянные ключи передаются напрямую. Telegram видит ботов, время и объём обмена. Короткий текст можно отправить через бота отдельно по согласию. Звонки, файлы и трафик сети идут напрямую.");
        privacy.Margin=new Thickness(3,14,3,7);
        var close=ActionButton(body,"Готово",dialog.Close);
        close.HorizontalAlignment=HorizontalAlignment.Right;
        string? last=null;
        void Render()
        {
            var current=coordinationGroup;
            bool joined=!string.IsNullOrEmpty(current.Room)&&!string.IsNullOrEmpty(current.Self)&&!current.Joining;
            status.Text=control.Status;
            renderVisit();
            peers.Visibility=joined?Visibility.Visible:Visibility.Collapsed;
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
                var section=new StackPanel{Margin=new Thickness(0,10,0,7)};
                list.Children.Add(section);
                var binding=CoordinationBinding.Parse(member.Binding);
                var peer=control.Peer(member.ID);
                Line(section,member.Name+"  ·  "+member.Address,13,true,Text);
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
                    ActionButton(buttons,"Отвязать",()=>control.Forget(member.ID));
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
