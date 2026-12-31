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
    bool openBotInvite;
    readonly System.Collections.Generic.Dictionary<string,string> dismissedBindings=new();
    bool HasBindingRequest(GroupMember device) =>
        device.Approved && device.Linked &&
        coordinator?.Waiting(device.ID)!=true && !string.IsNullOrEmpty(device.Binding) &&
        CoordinationBinding.Parse(device.Binding) is {} binding &&
        coordinator?.Peer(device.ID)?.Remote.Nonce!=binding.Nonce && (!dismissedBindings.TryGetValue(device.ID,out var ignored) || binding.Nonce!=ignored);
    GroupStatus coordinationGroup=new();
    Action? refreshCoordination;

    NetworkCoordination Coordinator => coordinator ??= MakeCoordinator();

    partial void MeshUpdated(GroupStatus status)
    {
        coordinationGroup=status;
        Coordinator.Update(status);
        UpdateReturn(status);
        coordinationLoaded.TrySetResult(true);
        SyncCoordinator();
        CoordinationChanged?.Invoke();
        refreshCoordination?.Invoke();
    }

    partial void MeshManual(string action,string peer)
    {
        bool cancelReturn=action=="cancel" && mesh.Pending is {} pending && IsReturning(pending.Ticket);
        ManualReturn(action,peer??"");
        coordinator?.Manual(action,peer??"",cancelReturn);
    }

    partial void MeshStopped()
    {
        coordinationLoaded.TrySetResult(false);
        Host.WatchReturnContacts?.Invoke(false);
        lanResume?.Dispose();
        localPriority.Reset();
        lanResume=null;
        coordinator?.Dispose();
        coordinator=null;
        CoordinationChanged?.Invoke();
        coordinationDialog?.Close();
    }

    partial void OpenNetworkCoordination()
    {
        OpenSharedSettings();
    }

    async void OpenSharedSettings()
    {
        if (meshClosed) return;
        try
        {
            var service=Host.LocalService?.Invoke();
            if (service==null && Host.LoadContacts!=null) service=await Host.LoadContacts();
            if (!meshClosed && service!=null) ContactSettings.Configure(Host,service);
        }
        catch (Exception ex) when (OrbitSession.ChatError(ex)) { if (!meshClosed) MeshNotice(ex.Message); }
    }

    internal void TelegramSettings(Window? owner=null)
    {
        if (meshClosed) return;
        if (coordinationDialog!=null) {coordinationDialog.Activate();return;}
        var dialog=MakeCoordinationDialog();
        if (owner!=null) dialog.Owner=owner;
        dialog.ShowDialog();
    }

    internal Window MakeCoordinationDialog()
    {
        var control=Coordinator;
        var coordinationAccent=OrbitPalette.Accent;
        var area=SystemParameters.WorkArea;
        var dialog=coordinationDialog=new Window
        {
            Owner=Host,Title="Telegram · Координация", FontFamily=FontFamily,
            Width=Math.Min(area.Width,666),Height=Math.Min(area.Height,805),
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
        // Keep diagnostics separate from the action controls. A new stage or
        // timestamp must not replace the focused button or a pending token edit.
        Action<string> Diagnostic(Panel panel,string name)
        {
            var value=MeshText("",13.5,Text);
            value.Margin=default;
            var note=Visuals.Panel(Chrome(ThemeTone.Inset,"#7012202B"),12,new Thickness(11,8,11,8),MeshRule);
            note.Margin=new Thickness(0,1,3,7);
            note.Visibility=Visibility.Collapsed;
            note.Child=value;
            AutomationProperties.SetName(note,name);
            panel.Children.Add(note);
            return text=>
            {
                if (value.Text==text) return;
                value.Text=text;
                note.Visibility=string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
            };
        }
        var proxyButton=MeshButton("Прокси",()=>MakeBotProxyDialog().ShowDialog());
        AutomationProperties.SetName(proxyButton,"Прокси Telegram");
        proxyButton.VerticalAlignment=VerticalAlignment.Center;
        var title=new DockPanel { Children={
            MeshEmblem("\uE72E",49),
            MeshStack(Label("Telegram",23,Text,true),Label("Координация  ·  Сеть Orbit",13,Muted)) }};
        var heading=MeshActionLine(title,MeshRow(proxyButton),465);
        heading.Margin=new Thickness(1,0,0,13);
        body.Children.Add(heading);
        var settings=Card(out _,true);
        var status=Line(settings,control.Status,18,true,Text);
        var identity=Line(settings,"");
        identity.Margin=new Thickness(0,0,0,6);
        var health=MeshStack();
        var banner=Visuals.Panel(Chrome(ThemeTone.Inset,"#7012202B"),14,new Thickness(14,11,14,10),MeshRule);
        banner.Child=health;
        banner.Margin=new Thickness(0,4,3,10);
        AutomationProperties.SetName(banner,"Состояние бота на этом ПК");
        settings.Children.Add(banner);
        var detailHead=Line(health,"",15,true,Text);
        var steps=new System.Windows.Controls.Primitives.UniformGrid {Rows=1,Columns=4,Margin=new Thickness(-3,4,-3,6)};
        var track=new (Border Bar,TextBlock Caption)[4];
        string[] labels={"Токен","Telegram","Webhook","Профиль"};
        for(int i=0;i<track.Length;i++)
        {
            var bar=Visuals.Panel(MeshRule,2);
            bar.Height=4;
            var label=MeshText(labels[i],12,Muted,true);
            label.Margin=new Thickness(0,4,0,0);
            track[i]=(bar,label);
            var segment=MeshStack(bar,label);
            segment.Margin=new Thickness(3,0,3,0);
            steps.Children.Add(segment);
        }
        health.Children.Add(steps);
        var detailBody=Line(health,"",14,false,Text);
        var detailTime=Line(health,"",12.5);
        detailTime.Margin=default;
        var warning=Chrome(ThemeTone.Danger,"#FFFFA5A9");
        var elapsed=new System.Windows.Threading.DispatcherTimer { Interval=TimeSpan.FromSeconds(1) };
        void ShowTime()
        {
            var check=control.Check;
            var stamp=DateTimeOffset.FromUnixTimeSeconds(check.Started).ToLocalTime().ToString("HH:mm:ss");
            long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string timing=check.RetryAt>0 ? (check.RetryAt>now ? "Повтор через "+(check.RetryAt-now)+" с" : "Повторяем…") :
                control.Busy && !check.Failed ? "Прошло "+Math.Max(0,now-check.Started)+" с" : stamp;
            detailTime.Text="Маршрут · "+check.Route+"     /     "+timing;
        }
        elapsed.Tick+=(_,_)=>ShowTime();
        void RenderCheck()
        {
            var check=control.Check;
            int stage=(int)check.Phase;
            elapsed.Stop();
            banner.Visibility=stage==0?Visibility.Collapsed:Visibility.Visible;
            if (stage==0) return;
            steps.Visibility=stage<=4 ? Visibility.Visible : Visibility.Collapsed;
            detailHead.Text=(stage<=4 ? "Шаг "+stage+" из 4  ·  ":"")+check.Title;
            detailHead.Foreground=check.Failed ? warning : stage==5 ? coordinationAccent : Text;
            banner.BorderBrush=check.Failed ? warning : MeshRule;
            detailBody.Text=check.Detail;
            for(int i=0;i<track.Length;i++)
            {
                var (bar,caption)=track[i];
                bool selected=i+1==stage;
                bar.Background=selected && check.Failed ? warning : i<stage ? coordinationAccent : MeshRule;
                caption.Foreground=selected && check.Failed ? warning : selected ? Text : Muted;
            }
            ShowTime();
            if (check.RetryAt>0 || control.Busy && !check.Failed) elapsed.Start();
        }
        var tokenEdge=Chrome(ThemeTone.Edge,"#617D96BC");
        var tokenPanel=Panel(Chrome(ThemeTone.Inset,"#CD11182B"),14,new Thickness(13,1,1,1),tokenEdge);
        tokenPanel.Margin=new Thickness(0,0,3,7);
        var token=new PasswordBox
        {
            MinHeight=42,MaxLength=220,Padding=new Thickness(12,8,12,8),
            BorderThickness=default,Background=Brushes.Transparent,CaretBrush=coordinationAccent,
            SelectionBrush=Chrome(ThemeTone.Selected,"#BD5A77A2"),
            Foreground=Text,PasswordChar='●',FontSize=14,VerticalContentAlignment=VerticalAlignment.Center
        };
        AutomationProperties.SetName(token,"Токен бота из BotFather");
        var account=MeshStack();
        settings.Children.Add(account);
        var hints=MeshStack();
        account.Children.Add(hints);
        void Step(string number,string title,string hint)
        {
            var badge=Panel(MeshControl,11);
            badge.Width=badge.Height=32;
            badge.Margin=new Thickness(0,0,12,0);
            badge.VerticalAlignment=VerticalAlignment.Top;
            var numeral=Label(number,14,OrbitPalette.Accent,true);
            numeral.HorizontalAlignment=HorizontalAlignment.Center;
            numeral.VerticalAlignment=VerticalAlignment.Center;
            badge.Child=numeral;
            hints.Children.Add(new DockPanel {Margin=new Thickness(0,8,0,0),Children={
                badge,MeshStack(MeshText(title,15,Text,true),MeshText(hint,13.5,Muted))}});
        }
        Step("1","Создайте своего бота","Откройте @BotFather в Telegram. Отправьте /newbot, задайте имя и уникальное имя пользователя с окончанием bot.");
        var help=MeshRow(MeshButton("Открыть BotFather",()=>
        {
            try {System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://t.me/BotFather"){UseShellExecute=true});}
            catch (Exception) {status.Text="Откройте @BotFather в Telegram и отправьте /newbot.";}
        }),MeshButton("Копировать /newbot",()=>
        {
            try {Clipboard.SetText("/newbot");status.Text="Команда скопирована. Отправьте её @BotFather.";}
            catch(System.Runtime.InteropServices.ExternalException){status.Text="Введите /newbot в чате @BotFather.";}
        }));
        help.Margin=new Thickness(44,0,0,6);
        hints.Children.Add(help);
        Step("2","Разрешите связь между ботами","В @BotFather откройте настройки своего бота и включите Bot-to-Bot Communication Mode. Друг делает то же самое у себя.");
        Step("3","Вставьте свой токен","Скопируйте токен из @BotFather и вставьте сюда. Он хранится на этом ПК. Отправлять его другу не нужно.");
        var instructions=MeshButton("Как получить токен",()=>hints.Visibility=
            hints.Visibility==Visibility.Visible ? Visibility.Collapsed : Visibility.Visible);
        instructions.HorizontalAlignment=HorizontalAlignment.Left;
        instructions.Visibility=Visibility.Collapsed;
        account.Children.Add(instructions);
        tokenPanel.Child=new DockPanel { Children={Glyph("\uE8D7",16,coordinationAccent),token} };
        token.GotKeyboardFocus+=(_,_)=>tokenPanel.BorderBrush=coordinationAccent;
        token.LostKeyboardFocus+=(_,_)=>tokenPanel.BorderBrush=tokenEdge;
        account.Children.Add(tokenPanel);
        var actions=new WrapPanel();
        settings.Children.Add(actions);
        bool editing=false;
        var manage=ActionButton(actions,"Настроить бота",()=>
        {
            editing=!editing;
            if (!editing) token.Clear();
            refreshCoordination?.Invoke();
            if (editing) token.Focus();
        });
        var enable=ActionButton(actions,"Подключить",async ()=>
        {
            if (control.Busy) return;
            string secret=token.Password;
            if (control.Own!=null && secret.Length>0 && !control.SameToken(secret) &&
                MessageBox.Show(dialog,"При смене бота потребуется заново привязать участников. Продолжить?",
                    dialog.Title,MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
            ((ScrollViewer)dialog.Content).ScrollToTop();
            await control.Enable(secret);
            if (coordinationDialog!=dialog) return;
            if (control.Connected) { token.Clear();editing=false; refreshCoordination?.Invoke(); }
            else if (control.Check.Failed) ((ScrollViewer)dialog.Content).ScrollToTop();
        },true);
        bool HasToken()
        {
            using var password=token.SecurePassword;
            return password.Length!=0;
        }
        token.PasswordChanged+=(_,_)=>enable.IsEnabled=!control.Busy && !coordinationGroup.Joining && !coordinationGroup.Revoked &&
            (HasToken() || control.Own!=null);
        token.KeyDown+=(_,e)=>
        {
            if (e.Key!=System.Windows.Input.Key.Enter || !enable.IsEnabled) return;
            e.Handled=true;
            enable.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        };
        var off=ActionButton(actions,"Отключить",()=>{token.Clear();control.Disable(false);});
        var erase=ActionButton(actions,"Забыть бота",()=>
        {
            if (MessageBox.Show(dialog,"Удалить сохранённый токен и ключи координации с этого ПК?",
                dialog.Title,MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes)
            {token.Clear();control.Disable(true);}
        },danger:true);
        var switches=MeshStack();
        settings.Children.Add(switches);
        var autoTitle=MeshText("Возвращаться в эту сеть при запуске Orbit",14);
        autoTitle.Margin=default;
        var auto=new CheckBox{Content=autoTitle,Foreground=Text,Margin=new Thickness(0,13,0,4)};
        AutomationProperties.SetName(auto,autoTitle.Text);
        auto.Click+=(_,_)=>SetNetworkStartup(auto.IsChecked==true);
        switches.Children.Add(auto);
        var bindTitle=MeshText("Автопривязка подтверждённых устройств",14);
        bindTitle.Margin=default;
        var bindAuto=new CheckBox{Content=bindTitle,Foreground=Text,Margin=new Thickness(0,7,0,4)};
        AutomationProperties.SetName(bindAuto,bindTitle.Text);
        bindAuto.Click+=(_,_)=>control.SetAutoBind(bindAuto.IsChecked==true);
        switches.Children.Add(bindAuto);
        Line(switches,"Для всех подтверждённых устройств включите автопривязку на обоих ПК. Для отдельных друзей отправляйте запросы вручную.",13);
        var visits=MeshStack();
        var renderVisit=VisitPanel(dialog,visits,control,(ScrollViewer)dialog.Content);
        var peers=Card(out var peerCard);
        var peerTitle=Line(peers,"Связь с друзьями",17,true,Text);
        var peerHelp=Line(peers,"");
        var list=new StackPanel();
        var progress=new System.Collections.Generic.Dictionary<string,Action<string>>();
        peers.Children.Add(list);
        body.Children.Add(visits);
        var privacy=MeshText("Боты помогают восстановить связь. Telegram видит время и объём обмена. Звонки, файлы и игровой трафик идут напрямую.",12.5,Muted);
        privacy.Margin=new Thickness(3,3,3,0);
        var close=MeshButton("Готово",dialog.Close);
        body.Children.Add(MeshActionLine(privacy,MeshRow(close),450));
        close.HorizontalAlignment=HorizontalAlignment.Right;
        string? last=null;
        bool? showingSetup=null;
        void RenderRecovery()
        {
            RenderCheck();
            if (peerCard.Visibility!=Visibility.Visible) return;
            foreach (var (member,update) in progress)
                update(control.RecoveryStatus(member));
        }
        void Render()
        {
            var current=coordinationGroup;
            RenderCheck();
            proxyButton.IsEnabled=!current.Revoked && !current.Joining && !control.Visiting && (!control.Busy || control.Enabled);
            ((TextBlock)proxyButton.Content).Text="Прокси  ·  "+control.Proxy.Title;
            proxyButton.ToolTip="Подключение Telegram через SOCKS5";
            bool joined=!string.IsNullOrEmpty(current.Room)&&!string.IsNullOrEmpty(current.Self)&&!current.Joining;
            bool saved=control.Own!=null;
            bool verified=control.Connected && control.Status.StartsWith("Подключён @",StringComparison.Ordinal);
            status.Text=!control.Connected && !control.Busy && !saved && control.Status=="Выключено"
                ? "Подключите Telegram на этом ПК" : control.Status;
            renderVisit();
            if (!saved) editing=false;
            manage.Visibility=saved ? Visibility.Visible : Visibility.Collapsed;
            if (showingSetup!=editing)
            {
                showingSetup=editing;
                var text=editing ? "Свернуть" : "Настроить бота";
                manage.Content=Label(text,13.5,Text,true);
                AutomationProperties.SetName(manage,text);
            }
            account.Visibility=editing || !saved ? Visibility.Visible : Visibility.Collapsed;
            bool failed=control.Check.Failed;
            bool compact=control.Busy || failed;
            if (instructions.Visibility!=(compact?Visibility.Visible:Visibility.Collapsed))
            {
                instructions.Visibility=compact?Visibility.Visible:Visibility.Collapsed;
                hints.Visibility=compact?Visibility.Collapsed:Visibility.Visible;
            }
            string button=control.Busy ? "Подключение…" : failed ? "Повторить" : "Подключить";
            if (AutomationProperties.GetName(enable)!=button)
            {
                enable.Content=Label(button,13.5,Dark,true);
                AutomationProperties.SetName(enable,button);
            }
            string stop=control.Busy ? "Отменить проверку" : "Отключить";
            if (AutomationProperties.GetName(off)!=stop)
            {
                off.Content=Label(stop,13.5,Text,true);
                AutomationProperties.SetName(off,stop);
            }
            manage.IsEnabled=!control.Busy;
            enable.Visibility=editing || !control.Connected ? Visibility.Visible : Visibility.Collapsed;
            switches.Visibility=control.Connected && !editing ? Visibility.Visible : Visibility.Collapsed;
            off.Visibility=control.Busy || saved && (editing || control.Enabled) ? Visibility.Visible : Visibility.Collapsed;
            erase.Visibility=saved && editing ? Visibility.Visible : Visibility.Collapsed;
            bool wasVisible=peerCard.Visibility==Visibility.Visible;
            peerCard.Visibility=(control.Connected || saved && joined) && !editing && !current.Revoked &&
                control.Invitation==null ? Visibility.Visible:Visibility.Collapsed;
            bool requests=joined && current.Members.Any(HasBindingRequest);
            peerTitle.Text=requests ? "Запрос на привязку" : joined ? "Связь с друзьями" : "Свяжитесь с другом в Orbit";
            peerHelp.Text=!control.Connected ? "Для обмена через Telegram подключите своего бота. Привязки друзей сохранены на этом ПК." :
                !joined || current.Members.Length==0 ?
                "Уже общаетесь по локальной сети? В «Сетях» один создаёт сеть и нажимает «Показывать друзьям». Второй выбирает «Сети друзей» → «Запросить вход». Сверьте код на обоих ПК, затем вернитесь сюда." :
                requests ? "Проверьте имя друга и подтвердите запрос. После обрыва Orbit сможет снова соединить вас без обмена кодами. Разрешения VPN останутся прежними." :
                current.Members.Any(m=>control.Waiting(m.ID)) ? "Запрос отправлен. Другу нужно открыть «Сети → Координация» и выбрать «Принять привязку»." :
                current.Members.All(m=>control.Peer(m.ID)!=null) ? "Привязки сохранены. Для автосвязи после перезапуска включите запуск координации вместе с Orbit на обоих ПК." :
                !current.Members.Any(m=>m.Approved && m.Linked && control.Peer(m.ID)==null) ? "Сначала подключитесь к другу в «Сетях» и сверьте код. Затем здесь можно будет привязать ботов." :
                "Нажмите «Запросить привязку». Друг принимает запрос в этом же меню. Orbit сам обменяется данными ботов по проверенному соединению.";
            identity.Visibility=verified ? Visibility.Collapsed : Visibility.Visible;
            identity.Text=control.Own is { } own ? "@"+own.Username+"  ·  "+(control.Connected?"бот на этом ПК":"сохранён на этом ПК") :
                "Каждый использует своего бота. Для обоих ПК настройка одинаковая.";
            enable.IsEnabled=!current.Revoked&&!current.Joining&&!control.Busy&&!control.Visiting;
            token.IsEnabled=enable.IsEnabled;
            enable.IsEnabled=token.IsEnabled && (HasToken() || control.Own!=null);
            off.IsEnabled=control.Enabled||control.Busy;
            erase.IsEnabled=!control.Busy;
            auto.IsChecked=control.Startup;
            auto.IsEnabled=control.Connected;
            bindAuto.IsEnabled=control.Connected && !current.Revoked && !current.Joining;
            bindAuto.IsChecked=control.AutoBind;
            var signature=string.Join("|",current.Members.Select(m=>m.ID+"/"+m.Ticket+"/"+m.Name+"/"+m.Linked+"/"+m.Approved+"/"+m.Founder+
                "/"+(string.IsNullOrEmpty(m.Binding) ? "" : CoordinationBinding.Parse(m.Binding)?.Nonce)+"/"+control.Peer(m.ID)?.Remote.Bot+"/"+control.Peer(m.ID)?.Paused+"/"+control.Waiting(m.ID)))
                +"/"+control.Connected+"/"+joined+"/"+(control.Connected ? "" : control.BotSummary);
            if (signature==last)
            {
                if (!wasVisible && peerCard.Visibility==Visibility.Visible) RenderRecovery();
                return;
            }
            last=signature;
            list.Children.Clear();
            progress.Clear();
            if (!joined || current.Members.Length==0) return;
            var duplicates=current.Members.GroupBy(m=>m.Name.Trim(),StringComparer.OrdinalIgnoreCase)
                .Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach(var member in current.Members.OrderByDescending(HasBindingRequest).ThenByDescending(m=>m.Linked))
            {
                var section=new StackPanel();
                var divider=Visuals.Panel(Brushes.Transparent,0,new Thickness(0,12,0,0),MeshRule);
                divider.BorderThickness=new Thickness(0,1,0,0);
                divider.Margin=new Thickness(0,8,0,3);
                divider.Child=section;
                list.Children.Add(divider);
                var binding=CoordinationBinding.Parse(member.Binding);
                var peer=control.Peer(member.ID);
                bool incoming=HasBindingRequest(member);
                bool duplicate=duplicates.Contains(member.Name.Trim());
                Line(section,member.Name + (duplicate ? "  ·  ID "+DeviceTag(member.ID) : "") + (member.Founder ? "  ·  Администратор" : ""),15,true,Text);
                string info=!member.Approved ? "Нужно подтвердить участие и повторно сверить код" :
                    incoming && peer!=null ? "Новый запрос от @"+binding!.Username+". Заменить прежнюю привязку?" :
                    peer!=null ? "@"+peer.Remote.Username+(peer.Paused ? " · на паузе" : !control.Connected ? " · "+control.BotSummary : member.Linked ? " · автосвязь включена" : " · нет прямой связи") :
                    !member.Linked?"Нужно прямое соединение":
                    control.Waiting(member.ID)?"Ожидание согласия на втором ПК":
                    incoming?"Входящий запрос от @"+binding!.Username+" · разрешить автоматическое восстановление?":"На связи · можно привязать ботов";
                Line(section,info,13.5,false,incoming || peer is {Paused:false} && member.Linked && control.Connected ? OrbitPalette.Accent : Muted);
                progress[member.ID]=Diagnostic(section,"Восстановление связи с "+member.Name);
                var buttons=new WrapPanel();
                section.Children.Add(buttons);
                if (member.Approved) ActionButton(buttons,"Написать",()=>OpenNetworkText(member.ID));
                if (peer==null || incoming)
                {
                    var bind=ActionButton(buttons,incoming && peer!=null ? "Заменить привязку" : incoming?"Принять привязку":control.Waiting(member.ID)?"Запрос отправлен":"Запросить привязку",async ()=>
                    {
                        if (!coordinationGroup.Members.Any(m=>m.Linked&&m.Approved&&m.ID==member.ID&&m.Ticket==member.Ticket &&
                            (!incoming || CoordinationBinding.Parse(m.Binding)?.Nonce==binding!.Nonce))) return;
                        if (peer!=null)
                        {
                            if (MessageBox.Show(dialog,"Заменить старую привязку новым запросом? Автосвязь возобновится после взаимного подтверждения. Резервный чат нужно будет разрешить заново.",dialog.Title,
                                MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes ||
                                !coordinationGroup.Members.Any(m=>m.ID==member.ID && m.Linked && m.Ticket==member.Ticket &&
                                CoordinationBinding.Parse(m.Binding)?.Nonce==binding!.Nonce) || control.Peer(member.ID)!=peer) return;
                            control.Forget(member.ID);
                        }
                        await control.Bind(member.ID);
                    },true);
                    if (incoming) ActionButton(buttons,"Скрыть",()=>
                    {
                        dismissedBindings[member.ID]=binding!.Nonce;
                        last=null;
                        Render();
                    });
                    bind.IsEnabled=member.Approved&&member.Linked&&control.Connected&&!control.Waiting(member.ID);
                }
                else
                {
                    if (peer.Paused) ActionButton(buttons,"Возобновить",()=>SetReconnectPause(member.ID,false),true);
                    else
                    {
                        if (!member.Linked && member.Approved) ActionButton(buttons,"Повторить сейчас",()=>
                        {
                            if (control.Peer(member.ID) is { Paused:false } same && same==peer) SetReconnectPause(member.ID,false);
                        },true).IsEnabled=control.Connected;
                        ActionButton(buttons,"Пауза",()=>SetReconnectPause(member.ID,true));
                    }
                    ActionButton(buttons,"Отвязать",()=>
                    {
                        if (binding!=null) dismissedBindings[member.ID]=binding.Nonce;
                        control.Forget(member.ID);
                    },danger:true);
                }
            }
            RenderRecovery();
        }
        control.Changed+=Render;
        control.RecoveryChanged+=RenderRecovery;
        refreshCoordination=Render;
        dialog.Closed+=(_,_)=>
        {
            elapsed.Stop();
            token.Clear();
            control.Changed-=Render;
            control.RecoveryChanged-=RenderRecovery;
            refreshCoordination=null;
            coordinationDialog=null;
        };
        Render();
        return dialog;
    }
}
