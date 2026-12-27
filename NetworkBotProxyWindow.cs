using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

internal sealed partial class GroupNetworkWindow
{
    internal Window MakeBotProxyDialog()
    {
        var control=Coordinator;
        var current=control.Proxy;
        string mode=current.Mode;
        var area=SystemParameters.WorkArea;
        var dialog=new Window
        {
            Owner=coordinationDialog??Host,Title="Прокси Telegram · Orbit",FontFamily=FontFamily,
            Width=Math.Min(area.Width,588),SizeToContent=SizeToContent.Height,MaxHeight=area.Height,
            MinWidth=Math.Min(area.Width,364),MinHeight=Math.Min(area.Height,310),
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false,
            Background=MeshBackground,Foreground=Text,UseLayoutRounding=true
        };
        dialog.SourceInitialized+=(_,_)=>Native.SetDarkTitle(dialog,!OrbitPalette.IsLight);
        // Opening the SOCKS5 fields can extend a compact dialog past the taskbar.
        // Keep the action row on the same display without recentering on each edit.
        dialog.SizeChanged+=(_,e)=>
        {
            if (!dialog.IsLoaded || !e.HeightChanged || e.NewSize.Height<=e.PreviousSize.Height ||
                dialog.WindowState!=WindowState.Normal) return;
            var handle=new WindowInteropHelper(dialog).Handle;
            var work=System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
            if (Native.GetWindowRect(handle,out var bounds) && bounds.Bottom>work.Bottom && bounds.Top>work.Top)
                dialog.Top-=Math.Min(bounds.Bottom-work.Bottom,bounds.Top-work.Top)/VisualTreeHelper.GetDpi(dialog).DpiScaleY;
        };
        dialog.Resources[typeof(ScrollBar)]=ScrollbarStyle;
        var layout=new DockPanel();
        dialog.Content=layout;
        var body=new StackPanel{Margin=new Thickness(20,19,17,0),MaxWidth=750};
        var scroll=new ScrollViewer{Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};

        var accent=OrbitPalette.Accent;
        var heading=new DockPanel{Margin=new Thickness(0,0,0,12)};
        heading.Children.Add(MeshEmblem("\uE774",48));
        heading.Children.Add(MeshStack(MeshText("Прокси Telegram",22,Text,true),
            MeshText("Только для бота этой сети. Чаты, звонки и VPN работают как прежде.",13,Muted)));
        body.Children.Add(heading);
        var selector=new UniformGrid{Columns=3,Margin=new Thickness(-3,0,-3,12)};
        body.Children.Add(selector);

        var description=MeshText("",14,Muted);
        var options=MeshStack(description);
        body.Children.Add(MeshTile(true,options));

        var socks=MeshStack();
        options.Children.Add(socks);
        var address=current.Mode=="socks5" ? current.Address : "";
        if (address.StartsWith("socks5://",StringComparison.OrdinalIgnoreCase)) address=address[9..];
        var host=MeshField(socks,"Адрес SOCKS5","127.0.0.1:1080",address);
        host.MaxLength=2048;
        host.IsUndoEnabled=false;
        var left=MeshStack();
        var user=MeshField(left,"Логин SOCKS5","Необязательно",current.Mode=="socks5" ? current.User : "");
        user.MaxLength=255;
        user.IsUndoEnabled=false;
        var password=new PasswordBox
        {
            Password=current.Mode=="socks5" ? current.Password : "",PasswordChar='●',FontSize=15,MaxLength=255,Height=47,
            Background=Brushes.Transparent,BorderThickness=default,Padding=new Thickness(12,0,12,0),
            Foreground=Text,CaretBrush=accent,VerticalContentAlignment=VerticalAlignment.Center
        };
        AutomationProperties.SetName(password,"Пароль SOCKS5");
        var rim=Chrome(ThemeTone.Edge,"#627B92BD");
        var border=Panel(Chrome(ThemeTone.Inset,"#CC11172B"),15,default,rim);
        border.Child=password;
        border.Margin=new Thickness(0,0,0,12);
        password.GotKeyboardFocus+=(_,_)=>border.BorderBrush=accent;
        password.LostKeyboardFocus+=(_,_)=>border.BorderBrush=rim;
        var right=MeshStack(MeshText("Пароль SOCKS5",13,Text,true),border);
        var columns=new UniformGrid{Columns=2,Children={left,right}};
        columns.SizeChanged+=(_,e)=>
        {
            bool wide=e.NewSize.Width>=390;
            columns.Columns=wide ? 2 : 1;
            left.Margin=wide ? new Thickness(0,0,5,0) : default;
            right.Margin=wide ? new Thickness(5,0,0,0) : default;
        };
        socks.Children.Add(columns);
        socks.Children.Add(MeshText("Если авторизация не нужна, оставьте оба поля пустыми.",13,Muted));
        socks.Children.Add(new Border{Height=1,Background=MeshRule,Margin=new Thickness(0,7,0,10)});
        var warp=MeshButton("Cloudflare One Client",()=>
        {
            user.Clear();
            password.Clear();
            host.Text="127.0.0.1:40000";
            host.Focus();
            host.Select(host.Text.LastIndexOf(':')+1,5);
        });
        warp.Margin=default;
        warp.ToolTip="Подставить 127.0.0.1:40000 и очистить поля авторизации. В режиме полного VPN локальный прокси может быть недоступен.";
        var local=MeshStack(MeshText("Режим Local proxy в Zero Trust",14,Text,true),
            MeshText("Кнопка подставит 127.0.0.1:40000. Настройки Cloudflare останутся прежними.",13,Muted));
        socks.Children.Add(MeshActionLine(local,MeshRow(warp),435));

        var status=MeshText("",13.5,Muted);
        status.Margin=new Thickness(2,0,2,7);
        var test=MeshButton("Проверить",null);
        var save=MeshButton("Сохранить",null,true);
        var cancel=MeshButton("Отмена",dialog.Close);
        cancel.IsCancel=true;
        var actions=MeshRow(test,save,cancel);
        actions.HorizontalAlignment=HorizontalAlignment.Right;
        var footer=MeshStack(status,actions);
        footer.MaxWidth=750;
        footer.Margin=new Thickness(18,2,12,13);
        DockPanel.SetDock(footer,Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(scroll);
        var modes=new Dictionary<string,(Button Button,TextBlock Label)>();
        CancellationTokenSource? active=null;
        bool closed=false;
        void Status(string text,bool? ok=null)
        {
            status.Text=text;
            status.Foreground=ok==true ? accent : ok==false ? Chrome(ThemeTone.Danger,"#FFFFB8BE") : Muted;
        }
        NetworkBotProxy Draft() => mode=="socks5" ?
            new(){Mode=mode,Address=host.Text,User=user.Text,Password=password.Password} :
            new(){Mode=mode};
        void Changed()
        {
            if (closed) return;
            active?.Cancel();
            active=null;
            bool valid=Draft().TryNormalize(out _,out var error);
            test.IsEnabled=save.IsEnabled=valid;
            if (valid) Status("Проверка выполняется без токена бота.");
            else if (mode=="socks5" && string.IsNullOrWhiteSpace(host.Text)) Status("Введите адрес и порт прокси или выберите Cloudflare One Client.");
            else Status(error,false);
        }
        void Select(string key)
        {
            mode=key;
            foreach (var (id,(button,label)) in modes)
            {
                bool on=id==key;
                button.Background=on ? accent : MeshControl;
                button.BorderBrush=on ? Brushes.Transparent : MeshRule;
                label.Foreground=on ? Dark : Text;
                AutomationProperties.SetItemStatus(button,on?"Выбрано":"");
            }
            socks.Visibility=key=="socks5" ? Visibility.Visible : Visibility.Collapsed;
            description.Text=key switch
            {
                "direct"=>"Бот подключится к Telegram напрямую, без системного прокси.",
                "socks5"=>"Бот подключится к Telegram только через указанный прокси.",
                "system"=>"Бот использует системные настройки прокси Windows и .NET.",
                _=>"Выберите способ подключения бота к Telegram."
            };
            Changed();
            scroll.ScrollToTop();
        }
        foreach (var (key,title) in new[]{("system","Система"),("direct","Напрямую"),("socks5","SOCKS5")})
        {
            var button=MeshButton(title,()=>Select(key));
            button.Padding=new Thickness(6,7,6,7);
            button.Margin=new Thickness(3,0,3,0);
            modes.Add(key,(button,(TextBlock)button.Content));
            selector.Children.Add(button);
        }
        host.TextChanged+=(_,_)=>{password.Clear();Changed();};
        user.TextChanged+=(_,_)=>Changed();
        password.PasswordChanged+=(_,_)=>Changed();
        // Reject links with embedded credentials before WPF inserts their text.
        foreach (var field in new Control[]{host,user,password})
        {
            field.AllowDrop=false;
            DataObject.AddPastingHandler(field,(_,e)=>
            {
                string? value;
                try
                {
                    value=e.SourceDataObject.GetData(DataFormats.UnicodeText) as string ??
                        e.SourceDataObject.GetData(DataFormats.Text) as string;
                }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    e.CancelCommand();
                    Status("Буфер обмена занят. Повторите вставку.",false);
                    return;
                }
                bool unsafeLink=value==null || value.Contains("tg://",StringComparison.OrdinalIgnoreCase) ||
                    value.Contains("t.me/proxy",StringComparison.OrdinalIgnoreCase) ||
                    value.Contains("secret=",StringComparison.OrdinalIgnoreCase) ||
                    field==host && value.IndexOfAny(['@','?','#'])>=0 ||
                    value.Contains("://",StringComparison.Ordinal) &&
                        (field!=host || !value.TrimStart().StartsWith("socks5://",StringComparison.OrdinalIgnoreCase));
                if (!unsafeLink) return;
                e.CancelCommand();
                Status("Для SOCKS5 вставьте только адрес и порт. Логин и пароль вводятся отдельно.",false);
            });
        }
        test.Click+=async (_,_) =>
        {
            if (active!=null || !Draft().TryNormalize(out var choice,out _)) return;
            using var request=new CancellationTokenSource();
            active=request;
            test.IsEnabled=false;
            Status($"Проверяем HTTPS без токена бота · {choice.Title}…");
            try
            {
                await choice.ProbeAsync(request.Token);
                if (closed || active!=request) return;
                Status($"Telegram доступен · {choice.Title}. Нажмите «Сохранить». Токен проверяется при подключении бота.",true);
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (NetworkBotException error)
            {
                if (!closed && active==request) Status(choice.Title+" · "+error.Explain(choice.Mode),false);
            }
            finally
            {
                if (!closed && active==request) { active=null;test.IsEnabled=true; }
            }
        };
        save.Click+=(_,_) =>
        {
            var error=control.SetProxy(Draft());
            if (error.Length!=0) {Status(error,false);return;}
            dialog.Close();
        };
        dialog.Closed+=(_,_) =>
        {
            closed=true;
            active?.Cancel();
            active=null;
            password.Clear();
            refreshCoordination?.Invoke();
        };
        Select(mode);
        return dialog;
    }
}
