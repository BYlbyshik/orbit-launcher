using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

internal static class ContactSettings
{
    static TextBlock Note(string content, bool heading = false)
    {
        var label = Label(content, heading ? 15 : 13, heading ? Text : Muted, heading);
        label.TextWrapping = TextWrapping.Wrap;
        label.Margin = new Thickness(0, 0, 0, 10);
        return label;
    }

    static Window Dialog(Window owner, string title, string lead, out StackPanel body)
    {
        body = new StackPanel { Margin = new Thickness(24,22,24,20) };
        var dialog = new Window
        {
            Owner = owner, Title = title + " · Orbit", WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(486, SystemParameters.WorkArea.Width), SizeToContent = SizeToContent.Height,
            MaxHeight = SystemParameters.WorkArea.Height * .92, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
            Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            Background = Chrome(ThemeTone.Window, "#121522"), Foreground = Text, FontFamily = new FontFamily("Segoe UI")
        };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,0,0,12) };
        var icon = Panel(Chrome(ThemeTone.Selected,"#28334B"), 13, new Thickness(10));
        icon.Child = Glyph("\uE774", 19, OrbitPalette.Accent);
        icon.Margin = new Thickness(0,0,12,0);
        header.Children.Add(icon);
        header.Children.Add(Label(title, 21, Text, true));
        body.Children.Add(header);
        body.Children.Add(Note(lead));
        return dialog;
    }

    static Button Action(string title, bool primary = false)
    {
        var button = Button(title, null, primary ? OrbitPalette.Accent : null, new Thickness(14,10,14,10));
        if (primary) button.Foreground = Dark;
        button.Margin = new Thickness(0,8,7,0);
        button.FontWeight = FontWeights.SemiBold;
        return button;
    }

    static string Short(string value) => string.Join(" ", Enumerable.Range(0,4).Select(n => value.Substring(n*4,4)));

    static readonly ControlTemplate switchTemplate = (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
        <ControlTemplate TargetType="CheckBox" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <DockPanel Background="Transparent" x:Name="Row" MinHeight="30">
            <Border x:Name="Track" DockPanel.Dock="Right" CornerRadius="12" Width="42" Height="24"
                    Margin="10,0,0,0" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="1">
              <Border x:Name="Dot" Width="16" Height="16" Margin="3,0" CornerRadius="8"
                      HorizontalAlignment="Left" Background="{TemplateBinding Foreground}"/>
            </Border>
            <ContentPresenter VerticalAlignment="Center"/>
          </DockPanel>
          <ControlTemplate.Triggers>
            <Trigger Property="IsChecked" Value="True">
              <Setter TargetName="Track" Property="Background" Value="{Binding Tag,RelativeSource={RelativeSource TemplatedParent}}"/>
              <Setter TargetName="Dot" Property="HorizontalAlignment" Value="Right"/>
              <Setter TargetName="Dot" Property="Background" Value="{Binding Background,RelativeSource={RelativeSource TemplatedParent}}"/>
            </Trigger>
            <Trigger Property="IsEnabled" Value="False"><Setter TargetName="Row" Property="Opacity" Value=".55"/></Trigger>
            <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="Track" Property="BorderBrush" Value="{Binding Foreground,RelativeSource={RelativeSource TemplatedParent}}"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """);

    static CheckBox Toggle(string title, bool enabled)
    {
        var caption=Label(title,16,Text,true);
        caption.TextWrapping=TextWrapping.Wrap;
        var control=new CheckBox
        {
            IsChecked=enabled, Content=caption, Foreground=Text, Background=Chrome(ThemeTone.Inset,"#101424"),
            BorderBrush=Line, Tag=OrbitPalette.Accent, Template=switchTemplate,
            Margin=new Thickness(0,0,0,9), Cursor=System.Windows.Input.Cursors.Hand
        };
        System.Windows.Automation.AutomationProperties.SetName(control,title);
        return control;
    }

    internal static bool Configure(TransportWindow owner, LocalMessenger service, string? proposal = null)
    {
        var current = service.ActiveCoordinator;
        var saved = service.Profile.Coordinator?.Server ?? "";
        var setup = service.SetupCoordinator;
        var dialog = Dialog(owner,"Координация",
            "Выберите сервер, Telegram или оба способа. Сначала Orbit проверяет локальную связь. VPN всегда включается отдельно.", out var body);
        dialog.Width=Math.Min(536,SystemParameters.WorkArea.Width);
        dialog.SourceInitialized+=(_,_)=>Native.SetDarkTitle(dialog,!OrbitPalette.IsLight);
        dialog.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)]=ScrollbarStyle;
        var mode=Note("",true);
        mode.Foreground=OrbitPalette.Accent;
        body.Children.Add(mode);
        using var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        StackPanel Card()
        {
            var shell=Panel(OrbitGlass.Surface(),18,new Thickness(16,15,16,6),OrbitGlass.Rim());
            var content=new StackPanel();
            shell.Child=content;
            shell.Margin=new Thickness(0,0,0,10);
            body.Children.Add(shell);
            return content;
        }

        var server=Card();
        var enabled=Toggle("Сервер HTTPS",current!=null || proposal!=null || setup!=null);
        server.Children.Add(enabled);
        var entry=Input(out var url,"https://meet.example.org",OrbitPalette.Accent,proposal ?? saved);
        url.MaxLength=300;
        entry.Margin=new Thickness(0,0,0,10);
        System.Windows.Automation.AutomationProperties.SetName(url,"Адрес координатора");
        server.Children.Add(entry);
        var restore=Toggle("Восстанавливать сети Orbit",proposal==null && service.Profile.RestoreNetworks);
        server.Children.Add(restore);
        var scope=Note("");
        server.Children.Add(scope);
        if (proposal!=null)
            server.Children.Add(Note("Адрес из кода друга заменит текущий сервер. Проверьте его перед сохранением. Для сетей подтвердите выбор отдельно.",true));
        if (current!=null)
        {
            var fingerprint = new ContactCard(service.Id,"",current.Key,current.Server).Fingerprint;
            server.Children.Add(new Expander
            {
                Header="Ваши данные для сверки",Foreground=Text,Margin=new Thickness(0,0,0,10),
                Content=Note("ID     "+Short(service.Id)+"\nКлюч     "+Short(fingerprint))
            });
        }
        var state=Note("");
        server.Children.Add(state);

        var telegram=Card();
        var bot=Toggle("Telegram",false);
        var details=Action("Настроить Telegram");
        details.Margin=new Thickness(0,0,0,10);
        details.HorizontalAlignment=HorizontalAlignment.Left;
        var botInfo=Note("");
        telegram.Children.Add(bot);
        telegram.Children.Add(botInfo);
        telegram.Children.Add(details);
        body.Children.Add(Note("Сервер видит IP и время подключения. Для личных чатов используется STUN Google. Звонки и файлы идут напрямую."));
        var ok=Action("Готово",true);
        var cancel=Action("Закрыть");
        cancel.IsCancel=true;
        var footer=new WrapPanel { Children={ok,cancel} };
        body.Children.Add(footer);
        var panel=owner.CoordinationPanel;
        bool saving=false, loadingBot=false;
        bool ScopeOnly() => current!=null && url.Text.Trim()==current.Server && enabled.IsChecked==true;
        bool ServerChanged() => enabled.IsChecked==true
            ? current==null || url.Text.Trim()!=current.Server || restore.IsChecked!=service.Profile.RestoreNetworks
            : current!=null || setup!=null;
        void RenderServer()
        {
            bool on=enabled.IsChecked==true;
            bool changed=ServerChanged();
            enabled.IsEnabled=!saving && proposal==null;
            entry.IsEnabled=!saving;
            restore.IsEnabled=!saving && on;
            scope.Text=!on ? "Чтобы включить, укажите такой же адрес, как у друга." :
                restore.IsChecked==true ? "Один адрес для личных чатов и возврата к подтверждённым участникам сетей. У обоих должен быть один сервер." :
                "Для личных чатов обменяйтесь кодами в меню +. Сети не используют этот сервер.";
            if (saving) return;
            ok.Content=changed ? on ? ScopeOnly() ? "Сохранить" : "Проверить и сохранить" : "Отключить сервер" : "Готово";
            cancel.Visibility=changed || proposal!=null ? Visibility.Visible : Visibility.Collapsed;
            ok.IsEnabled=!on || !string.IsNullOrWhiteSpace(url.Text);
            state.Text=changed ? on ? ScopeOnly() ? "Адрес не изменится." :
                current!=null ? "Контакты с прежним адресом потребуют нового обмена кодами." :
                setup!=null && setup==url.Text ? "Адрес из установщика ожидает проверки." :
                "Проверьте и сохраните изменения." : "Адрес и ключи останутся на этом ПК." :
                on ? "Включён" : "Выключен";
            state.Foreground=on && !changed ? OrbitPalette.Accent : Muted;
        }
        var networkStatus=Note("");
        server.Children.Add(networkStatus);
        void RenderBot()
        {
            var control=panel?.Telegram;
            var name=panel?.RoomName is {Length:>0} room ? room : owner.CurrentSlot?.Name;
            var active=control is {Enabled:true} or {Busy:true};
            bool serverOn=enabled.IsChecked==true;
            string routes=(serverOn && restore.IsChecked==true,active) switch
            {
                (true,true)=>"Сервер + Telegram",
                (true,false)=>"Сервер",
                (false,true)=>"Telegram",
                _=>"Без координации"
            };
            mode.Text=(serverOn ? "Чаты · Сервер" : "Чаты · Без сервера")+"      Сети · "+routes;
            bot.IsChecked=active;
            bot.IsEnabled=!saving && !loadingBot && panel?.TelegramAvailable!=false;
            details.IsEnabled=!saving && !loadingBot && panel?.TelegramAvailable!=false;
            details.Content=control?.Own!=null ? "Бот и привязки" : "Настроить Telegram";
            string where=name is {Length:>0} ? "Сеть «"+name+"»" : "Сеть Orbit";
            botInfo.Text=loadingBot ? "Открываем настройки сети…" : panel==null ?
                where+"  ·  Откройте настройки бота, чтобы подключить эту сеть." :
                where+"  ·  "+(control?.Check.Failed==true ? control.BotHealth : control?.Status ?? "Недоступно")+
                "\nПриглашения и восстановление связи с привязанными устройствами.";
            networkStatus.Text=enabled.IsChecked==true && restore.IsChecked==true && !ServerChanged() ?
                panel?.ServerSummary ?? "Сеть начнёт использовать сервер при следующем подключении." : "";
            networkStatus.Visibility=networkStatus.Text=="" ? Visibility.Collapsed : Visibility.Visible;
        }
        void Refresh()
        {
            RenderServer();
            RenderBot();
        }
        async Task BotAction(bool openDetails)
        {
            bool turnOn=bot.IsChecked==true;
            if (loadingBot || saving) return;
            try
            {
                if (panel==null)
                {
                    loadingBot=true;
                    RenderBot();
                    panel=await owner.TelegramPanel(dialog,token);
                    if (token.IsCancellationRequested || panel==null) return;
                    panel.CoordinationChanged+=RenderBot;
                }
                if (!panel.TelegramAvailable || panel.Telegram is not {} control) return;
                if (openDetails || turnOn && control.Own==null) panel.TelegramSettings(dialog);
                else if (turnOn)
                {
                    if (!control.Enabled && !control.Busy) await control.Enable("");
                }
                else control.Disable(false);
            }
            catch (Exception ex) when (OrbitSession.ChatError(ex) || ex is TimeoutException)
            {
                if (!token.IsCancellationRequested) state.Text=ex.Message;
            }
            finally
            {
                loadingBot=false;
                if (!token.IsCancellationRequested) RenderBot();
            }
        }
        bot.Click+=async (_,_)=>await BotAction(false);
        details.Click+=async (_,_)=>await BotAction(true);
        if (panel!=null) panel.CoordinationChanged+=RenderBot;
        dialog.Closed+=(_,_)=>
        {
            lifetime.Cancel();
            if (panel!=null) panel.CoordinationChanged-=RenderBot;
        };
        enabled.Click+=(_,_)=>Refresh();
        restore.Click+=(_,_)=>Refresh();
        url.TextChanged+=(_,_)=>
        {
            enabled.IsChecked=true;
            Refresh();
        };
        ok.Click+=async (_,_)=>
        {
            if (saving || loadingBot) return;
            if (!ServerChanged()) { dialog.DialogResult=current!=null; return; }
            try
            {
                saving=true;
                ok.IsEnabled=false;
                Refresh();
                bool on=enabled.IsChecked==true;
                state.Text=on ? "Проверяем адрес и версию координатора…" : "Отключаем сервер…";
                var setting=on ? ScopeOnly() ? current : await owner.CheckContactServer(service,url.Text,token) : null;
                if (token.IsCancellationRequested) return;
                service.SaveCoordinator(setting,restore.IsChecked==true);
                if (setting!=current) owner.CloseContact();
                owner.CoordinationPanel?.SyncCoordinator(true);
                dialog.DialogResult=on;
            }
            catch (Exception ex) when (OrbitSession.ChatError(ex))
            {
                if (token.IsCancellationRequested) return;
                saving=false;
                Refresh();
                state.Text=ex.Message;
                state.Foreground=Chrome(ThemeTone.Danger,"#FFFFA5A9");
            }
        };
        Refresh();
        return dialog.ShowDialog()==true;
    }

    internal static ChatContact? Confirm(TransportWindow owner, LocalMessenger service, ContactCard card)
    {
        if (card.Id == service.Id) throw new FormatException("Это ваш собственный код.");
        if (service.IsBlocked(card.Id)) throw new InvalidOperationException("Сначала разблокируйте контакт.");
        if (service.Profile.DirectPins.Any(old => old.Id == card.Id && old.Key != card.Key))
            throw new InvalidOperationException("Ключ изменился. Сверьте его с другом и удалите прежнюю привязку в меню контакта.");
        var dialog = Dialog(owner,"Добавить друга", "Сверьте ID и ключ с другом по знакомому каналу. Каждый должен подтвердить код второго устройства.", out var body);
        var panel = Panel(Chrome(ThemeTone.Inset,"#101424"), 16, new Thickness(16,16,16,5), Line);
        panel.Child = new StackPanel { Children = { Note(card.Name,true), Note("ID     " + Short(card.Id) +
            "\nКлюч     " + Short(card.Fingerprint)), Note("Координатор",true), Note(card.Server) } };
        panel.Margin = new Thickness(0,5,0,14);
        body.Children.Add(panel);
        bool change = service.ActiveCoordinator?.Server != card.Server;
        body.Children.Add(Note(change ? "Для интернета потребуется отдельно проверить предложенный адрес." :
            "Orbit проверит доступные маршруты. При необходимости оба откройте беседу для прямого подключения."));
        var approve = Action(change ? "Проверить сервер…" : "Подтвердить",true);
        var lan = Action("Только LAN");
        var cancel = Action("Отмена");
        cancel.IsCancel = true;
        lan.Visibility = string.IsNullOrEmpty(card.Lan) ? Visibility.Collapsed : Visibility.Visible;
        body.Children.Add(new WrapPanel { Children = { approve,lan,cancel } });
        bool local = false;
        lan.Click += (_,_) => { local = true; dialog.DialogResult = true; };
        approve.Click += (_,_) => dialog.DialogResult = true;
        if (dialog.ShowDialog() != true) return null;
        if (local) return service.AddContact(card.Lan!);
        if (change && !Configure(owner,service,card.Server)) return null;
        return service.SaveContact(card.Contact,new(card.Id,card.Key,card.Server),service.ActiveCoordinator);
    }
}
