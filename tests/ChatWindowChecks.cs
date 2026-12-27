using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

// No real chat profile, desktop capture, microphone or webcam is needed.
static class ChatWindowChecks
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args is not ["--check-chat-window", "orbit" or "transport"] || args[1]!=OrbitComponents.Mode ||
            !Path.GetFileName(Environment.CurrentDirectory).StartsWith("orbit-chats-",StringComparison.Ordinal)) return 2;
        var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        app.Startup+=async (_,_) =>
        {
            int code=1;
            try
            {
                typeof(Catalog).GetProperty("Data",BindingFlags.Static | BindingFlags.NonPublic)!
                    .SetValue(null,Path.Combine(Environment.CurrentDirectory,"synthetic"));
                MenuTheme.Install(app);
                using var owner=new OrbitSession(app,preview:false,networkPreview:true);
                OrbitPalette.Apply(null,false,Color.FromRgb(193,167,255),Color.FromRgb(22,20,33),Color.FromRgb(52,47,72),false);
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(35));
                await owner.CheckChatWindow(timeout.Token);
                code=0;
            }
            catch(Exception e) { File.AppendAllText("report.txt",e.ToString()); }
            finally { app.Shutdown(code); }
        };
        return app.Run();
    }
}

sealed partial class OrbitSession
{
    static LocalMessenger ChatFixture(string name)
    {
        using var created=ChatIdentity.Create();
        byte[] bytes=created.Export(X509ContentType.Pfx);
        X509Certificate2 certificate;
        try { certificate=new(bytes,(string?)null,X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        var client=new LocalMessenger(Path.Combine(Catalog.Data,name),certificate,()=>[IPAddress.Loopback],0);
        client.Rename(name);
        return client;
    }

    internal async Task CheckChatWindow(CancellationToken token)
    {
        static void Check(bool success,string what)
        {
            if (!success) throw new InvalidOperationException(what);
            File.AppendAllText("report.txt","PASS "+what+Environment.NewLine);
        }
        async Task Wait(Func<bool> ready)
        {
            while(!ready()) await Task.Delay(35,token);
        }
        if (!OrbitComponents.Transport)
        {
            bool denied=false;
            try { await GetLocalChat(); }
            catch (InvalidOperationException) { denied=true; }
            Check(denied && localChat==null && chatLoading==null && !Directory.Exists(LocalChatFolder),
                "Orbit-only mode does not initialize the chat service or write a profile");
            return;
        }
        static T? Find<T>(DependencyObject root,Func<T,bool> match) where T:FrameworkElement
        {
            if (root is T target && match(target)) return target;
            for (int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
                if (Find(VisualTreeHelper.GetChild(root,i),match) is { } child) return child;
            return null;
        }
        var center=new TransportWindow(new FontFamily("Segoe UI"),()=>{}) {
            ShowInTaskbar=false,ShowActivated=false,IsHitTestVisible=false,Opacity=0,WindowStyle=WindowStyle.None,
            WindowStartupLocation=WindowStartupLocation.Manual,Left=0,Top=0,Width=1120,Height=710 };
        Native.MakeOverlayClickThrough(new WindowInteropHelper(center).EnsureHandle());
        void Capture(string name)
        {
            center.UpdateLayout();
            Check(!center.IsActive && !center.ShowActivated && center.Opacity==0,name);
            var view=(FrameworkElement)center.Content;
            var bitmap=new RenderTargetBitmap((int)view.ActualWidth,(int)view.ActualHeight,96,96,PixelFormats.Pbgra32);
            var fill=new DrawingVisual();
            using (var draw=fill.RenderOpen()) draw.DrawRectangle(center.Background,null,new Rect(view.RenderSize));
            bitmap.Render(fill);
            bitmap.Render(view);
            var encoder=new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output=File.Create(name+".png");
            encoder.Save(output);
        }
        using var a=ChatFixture("Лёша");
        using var b=ChatFixture("Мира");
        using var c=ChatFixture("Лев");
        localChat=a;
        try
        {
            var chat=LocalChatContent(a,center,null);
            center.PresentLocal(chat,false);
            center.Show();
            await Task.Delay(100,token);
            Button? Action(string name)=>Find<Button>(chat,item=>item.IsVisible && AutomationProperties.GetName(item)==name);
            Capture("chat-start");
            Check(Action("Настройки Transport")==null && Find<Button>(center,item=>
                item.IsVisible && AutomationProperties.GetName(item)=="Настройки Transport")!=null,"Transport settings");
            Check(Action("Через интернет")!=null && Action("Ввести код")!=null,"First run actions");
            center.Width=416;
            center.UpdateLayout();
            Check(Action("Контакты рядом")!=null && Action("Ввести код")!=null,"Narrow first run");
            Capture("chat-start-narrow");
            center.Width=1120;
            center.UpdateLayout();
            LocalMessenger[] clients=[a,b,c];
            foreach(var client in clients) client.Enable(true);
            foreach(var client in clients)
                foreach(var other in clients.Where(other=>other!=client)) client.AddContact(other.ContactCode());
            var group=a.CreateGroup("Вечерняя команда",[b.Id,c.Id]);
            Check(await a.InviteGroup(group.Id,token)==2,"Group invites on loopback");
            b.DecideGroup(group.Id,true);
            c.DecideGroup(group.Id,true);
            await b.SendGroup(group.Id,"Все в сборе? Я открыла карту с маяком.",token);
            await a.SendGroup(group.Id,"Через пару минут буду с вами.",token);
            await c.SendGroup(group.Id,"Возьму лодку и встречу вас у моста.",token);
            var call=Guid.NewGuid();
            b.AdvertiseGroupCall(group.Id,call);
            c.AdvertiseGroupCall(group.Id,call);
            selectChat!(group.Conversation);
            await Wait(()=>Find<Button>(chat,item=>item.Name=="GroupCallJoin" && item.IsVisible)!=null);
            Check(Find<TextBlock>(chat,t=>t.Text.Contains("2 участника") && t.IsVisible)!=null,"Live group roster");
            var row=Find<Button>(chat,item=>Equals(item.Tag,group.Conversation));
            selectChat(group.Conversation);
            Check(row!=null && ReferenceEquals(row,Find<Button>(chat,item=>Equals(item.Tag,group.Conversation))),
                "Unchanged directory buttons survive a refresh");
            var input=Find<TextBox>(chat,box=>box.Name=="ChatMessageInput")!;
            input.Text="До встречи у моста!";
            Action("Участники группы")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Capture("chat-group");
            center.Width=416;
            center.Height=575;
            center.UpdateLayout();
            Action("Закрыть список участников")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Capture("chat-group-narrow");
            Check(input.IsVisible && input.Text=="До встречи у моста!","Draft retained across layout change");
            a.SetContactAlias(b.Id,"Мира К.");
            await Wait(()=>Find<TextBlock>(chat,t=>t.Text=="Мира К." && t.IsVisible)!=null);
            Check(true,"Author alias updates in open transcript");
            center.Width=1040;
            center.Height=620;
            OrbitPalette.Apply(Color.FromRgb(68,96,187),true,Color.FromRgb(44,79,190),animate:false);
            await Task.Delay(140,token);
            Capture("chat-light");
            center.PrefillCode("ANS3.abc");
            center.UpdateLayout();
            Check(Find<TextBox>(center,t=>t.IsVisible && t.Text=="ANS3.abc")!=null && chat.IsVisible,
                "Network code transfer requires confirmation");
        }
        finally { center.Close();localChat=null; }
    }
}
