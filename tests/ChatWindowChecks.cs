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
using System.Windows.Documents;
using System.Windows.Input;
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
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(50));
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
        async Task Wait(Func<bool> ready,[System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ready))] string? step=null)
        {
            long deadline=Environment.TickCount64+8000;
            while(!ready())
            {
                if(Environment.TickCount64>=deadline) throw new TimeoutException("Timed out waiting for "+step);
                await Task.Delay(35,token);
            }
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
            // This window never takes focus. Inject a normal read receipt only
            // for the active transcript to exercise the directory's response.
            void Acknowledge(string conversation) => a.MarkRead(conversation,a.Profile.Messages
                .Where(m=>m.Conversation==conversation && m.Unread).Select(m=>(m.Id,m.Peer)).ToHashSet());
            var chat=LocalChatContent(a,center,null);
            center.PresentLocal(chat,false);
            center.Show();
            await Task.Delay(100,token);
            Button? Action(string name)=>Find<Button>(chat,item=>item.IsVisible && AutomationProperties.GetName(item)==name);
            Button? Named(string name)=>Find<Button>(chat,item=>item.IsVisible && item.Name==name);
            Button? Entry(string id)=>Find<Button>(chat,item=>item.IsVisible && Equals(item.Tag,id));
            TextBlock? Paragraph(string value)=>Find<TextBlock>(chat,t=>t.IsVisible && t.Text==value);
            static void Click(Button? button,[System.Runtime.CompilerServices.CallerArgumentExpression(nameof(button))] string? step=null)
            {
                if (button is not {IsEnabled:true,IsVisible:true})
                    throw new InvalidOperationException("Action is missing or disabled: "+step);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            static void Press(FrameworkElement field,Key key)
            {
                // Dispatch only to this control in the hidden test window.
                var args=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(field),
                    Environment.TickCount,key){RoutedEvent=UIElement.PreviewKeyDownEvent};
                field.RaiseEvent(args);
                if (!args.Handled)
                {
                    args.RoutedEvent=UIElement.KeyDownEvent;
                    field.RaiseEvent(args);
                }
            }
            bool Inside(FrameworkElement? element)
            {
                if (element is null) return false;
                var location=element.TranslatePoint(default,(FrameworkElement)center.Content);
                var extent=((FrameworkElement)center.Content).RenderSize;
                return element.IsVisible && element.ActualWidth>0 && element.ActualHeight>0 &&
                    location.X>=-1 && location.Y>=-1 &&
                    location.X+element.ActualWidth<=extent.Width+1 && location.Y+element.ActualHeight<=extent.Height+1;
            }
            Capture("chat-start");
            Check(Action("Настройки Messenger")==null && Find<Button>(center,item=>
                item.IsVisible && AutomationProperties.GetName(item)=="Настройки Messenger")!=null,"Transport settings");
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
            Click(Action("К списку чатов"));
            center.UpdateLayout();
            Check(Entry(b.Id)!=null && !input.IsVisible,"Compact back opens the directory");
            Check(Paragraph("Черновик · До встречи у моста!")!=null,"The compact directory previews the unsent draft");
            Capture("chat-list-narrow");
            Click(Entry(group.Conversation));
            center.UpdateLayout();
            Check(input.IsVisible && input.Text=="До встречи у моста!","Compact back keeps the group draft");
            Acknowledge(group.Conversation);
            center.Width=1140;
            center.Height=756;
            center.UpdateLayout();

            const string opening="Как насчёт прогулки после игры?";
            const string answer="Давай! Куда пойдём?";
            const string plan="Предлагаю пройти через парк, мимо старого вокзала, и выйти к воде. С набережной хорошо видно, как зажигаются огни на другом берегу.";
            const string location="Встречаемся у фонтана 🌙\nЯ буду там примерно в восемь.";
            const string draft="Захвачу фотоаппарат";
            await b.Send(a.Id,opening,token);
            await c.Send(a.Id,"Заглянешь к нам вечером?",token);
            await Wait(()=>a.Profile.Messages.Any(m=>m.Conversation==b.Id && m.Unread));
            var search=Find<TextBox>(chat,box=>box.Name=="ChatSearch")!;
            Click(Named("ChatFilterGroups"));
            await Wait(()=>Entry(group.Conversation)!=null && Entry(b.Id)==null);
            Check(Entry(c.Id)==null,"Groups filter hides personal chats");
            Click(Named("ChatFilterUnread"));
            await Wait(()=>Entry(b.Id)!=null && Entry(c.Id)!=null);
            Check(Entry(group.Conversation)==null,"Unread filter excludes the read group");
            search.Text="фраза без совпадений";
            await Wait(()=>Named("ChatFilterReset")!=null);
            Click(Named("ChatFilterReset"));
            await Wait(()=>Entry(group.Conversation)!=null && Entry(b.Id)!=null);
            Check(search.Text.Length==0,"Reset restores the whole directory and clears search");
            var groupRow=Entry(group.Conversation);
            Click(Entry(b.Id));
            await Wait(()=>Paragraph(opening)!=null);
            Check(ReferenceEquals(groupRow,Entry(group.Conversation)),"Changing the active chat preserves other directory rows");
            Check(input.Text=="" && Named("ChatSend") is {IsEnabled:false},"Peer composer starts with no leaked group draft");
            center.UpdateLayout();
            Check(Inside(Action("Эмодзи")),"Emoji button sits within the visible composer");
            await Wait(()=>Paragraph("Черновик · До встречи у моста!")!=null);
            Check(groupRow!=null && Find<TextBlock>(groupRow,t=>t.Text=="Черновик · До встречи у моста!")!=null,
                "The group draft previews beside a personal conversation");
            input.Text=answer;
            Click(Named("ChatSend"));
            await Wait(()=>input.Text.Length==0 && b.Profile.Messages.Any(m=>m.Conversation==a.Id && m.Text==answer));
            Check(b.Profile.Messages.Count(m=>m.Conversation==a.Id && m.Text==answer)==1,"Send button delivers once on loopback");
            foreach (string text in new[]{plan, "Покажу тебе одно место.",location})
                await b.Send(a.Id,text,token);
            await Wait(()=>Paragraph(location)!=null);
            Check(a.Profile.Messages.Any(m=>m.Conversation==b.Id && m.Unread),"Hidden window does not consume unread messages");
            Acknowledge(b.Id);
            input.Text=draft;
            await Task.Delay(180,token);
            var bubble=Find<Border>(chat,card=>card.ContextMenu!=null && Find<TextBlock>(card,t=>t.Text==location)!=null);
            var quote=bubble?.ContextMenu.Items.OfType<MenuItem>().FirstOrDefault(item=>Equals(item.Header,"Цитировать"));
            Check(quote is {IsEnabled:true},"Incoming messages offer a quote action");
            input.Select(0,7);
            quote!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            string prefix="> "+location.Replace('\n',' ')+Environment.NewLine;
            Check(input.Text==prefix+draft && input.CaretIndex==input.Text.Length,
                "A multiline quotation is flattened, prepended to the full draft and leaves the caret at the end");
            input.Select(0,prefix.Length);
            input.SelectedText="";
            Check(input.Text==draft,"Removing the quotation keeps the original response");
            Capture("chat-personal");
            center.Width=415;
            center.Height=645;
            center.UpdateLayout();
            await Task.Delay(120,token);
            Check(input.IsVisible && input.Text==draft && Paragraph(plan) is {ActualHeight:>42},
                "Long message wraps on a phone-sized window and input is preserved");
            Capture("chat-personal-narrow");
            double singleLine=input.ActualHeight;
            input.Text="Первая строка\r\nВторая строка\r\nТретья строка";
            center.UpdateLayout();
            Check(input.AcceptsReturn && input.LineCount>=3 && input.ActualHeight>singleLine+12 && Inside(input),
                $"Composer grows to fit several lines ({singleLine:F1} to {input.ActualHeight:F1})");
            input.Text=string.Join("\r\n",Enumerable.Repeat("Ещё одна строка",12));
            center.UpdateLayout();
            Check(input.LineCount>=12 && input.ActualHeight<=110 && Inside(Named("ChatSend")),
                "Lengthy drafts scroll inside the composer without hiding send");
            input.Text=draft;
            foreach(int width in new[]{380,640,810,835,1180})
            {
                center.Width=width;
                center.Height=width==380 ? 435 : 660;
                center.UpdateLayout();
                Check(input.Text==draft && input.ActualWidth>55 && Inside(input) && Inside(Named("ChatSend")) &&
                    Inside(Find<Button>(center,item=>item.IsVisible && AutomationProperties.GetName(item)=="Сети")),
                    $"Composer, send and network navigation stay inside {width}px layout");
            }
            center.Width=910;
            center.Height=740;
            center.UpdateLayout();
            foreach (string text in new[]{"Кстати, мост уже открыли.", "Обратно можем вернуться пешком.",
                "Успеем полюбоваться закатом и сделать несколько снимков.", "Берёшь камеру?"})
                await b.Send(a.Id,text,token);
            await Wait(()=>Paragraph("Берёшь камеру?")!=null);
            Acknowledge(b.Id);
            await Task.Delay(180,token);
            Capture("chat-series");
            Check(input.Text==draft,"Incoming message burst preserves a partially typed response");
            center.Width=416;
            center.Height=500;
            center.UpdateLayout();
            var history=Find<ScrollViewer>(chat,x=>x.IsVisible && x.ScrollableHeight>80 &&
                Find<TextBlock>(x,t=>t.Text=="Берёшь камеру?")!=null)!;
            history.ScrollToTop();
            await Wait(()=>Action("К последнему сообщению")!=null);
            Click(Action("К последнему сообщению"));
            await Wait(()=>Action("К последнему сообщению")==null && history.ScrollableHeight-history.VerticalOffset<1);
            Check(input.Text==draft,"Jump to latest returns to the bottom without dropping the draft");
            center.Width=1040;
            center.Height=790;
            center.UpdateLayout();
            Click(Named("ChatFilterUnread"));
            await Wait(()=>Entry(c.Id)!=null && Entry(b.Id)==null);
            Check(input.Text==draft && input.IsVisible,"A filter can hide the row without closing the active thread");
            Click(Named("ChatFilterAll"));
            search.Text=draft;
            await Wait(()=>Named("ChatFilterReset")!=null);
            Check(Entry(b.Id)==null && input.Text==draft,"An unsent draft is never indexed as a delivered message");
            search.Text="вокзал";
            search.Text="маяком";
            await Wait(()=>Entry(group.Conversation)!=null && Entry(b.Id)==null && Entry(c.Id)==null);
            Click(Entry(group.Conversation));
            await Wait(()=>Find<Border>(chat,card=>card.IsVisible && card.Name=="ChatSearchMatch")!=null);
            Check(input.Text=="До встречи у моста!","Last search wins, opens the result and restores the group draft");
            if (search.Text.Length!=0) Press(search,Key.Escape);
            await Wait(()=>Entry(b.Id)!=null);
            Click(Entry(b.Id));
            await Wait(()=>input.Text==draft);
            Check(search.Text=="" && Named("ChatSend") is {IsEnabled:true},"Back to a personal conversation restores draft and send action");
            Click(Action("Поиск в беседе"));
            var filter=Find<TextBox>(chat,box=>box.Name=="ChatThreadSearch" && box.IsVisible)!;
            bool Matched(string text)=>Find<Border>(chat,card=>card.IsVisible && card.Name=="ChatSearchMatch" &&
                Find<TextBlock>(card,t=>t.Text==text)!=null)!=null;
            filter.Text="маяком";
            await Wait(()=>Paragraph("Не найдено")!=null);
            filter.Text="?";
            await Wait(()=>Matched("Берёшь камеру?") && Paragraph("1 из 3")!=null);
            Click(Action("Раньше · Enter"));
            await Wait(()=>Matched(answer) && Paragraph("2 из 3")!=null);
            Click(Action("Позже · Shift+Enter"));
            await Wait(()=>Matched("Берёшь камеру?") && Paragraph("1 из 3")!=null);
            Check(input.Text==draft,"Earlier and later search results navigate between incoming and outgoing messages");
            filter.Text="вокзала";
            await Wait(()=>Matched(plan));
            bool Highlighted()=>Paragraph(plan)?.Inlines.OfType<Run>().Any(run=>run.Text=="вокзала" && run.Background!=null)==true;
            Check(input.Text==draft && search.Text=="" && Highlighted(),
                "Conversation search highlights the matching fragment in the open thread only");
            Capture("chat-search");
            Press(filter,Key.Escape);
            Check(!filter.IsVisible && input.Text==draft && !Highlighted() && !Matched(plan),
                "Esc clears search highlighting without losing the draft");
            Press(input,Key.Enter);
            await Wait(()=>input.Text.Length==0 && b.Profile.Messages.Any(m=>m.Conversation==a.Id && m.Text==draft));
            Check(b.Profile.Messages.Count(m=>m.Conversation==a.Id && m.Text==draft)==1,"Enter delivers the typed response exactly once");
            selectChat(group.Conversation);
            center.Width=1040;
            center.Height=620;
            OrbitPalette.Apply(Color.FromRgb(68,96,187),true,Color.FromRgb(44,79,190),animate:false);
            await Task.Delay(140,token);
            Capture("chat-light");
            center.PrefillCode("ANS3.abc");
            center.UpdateLayout();
            Check(Find<TextBox>(center,t=>t.IsVisible && t.Text=="ANS3.abc")!=null && chat.IsVisible,
                "Network code transfer requires confirmation");

            // Use the quieter peer to keep both bursts within the receive budget.
            selectChat(c.Id);
            input.Text=draft;
            foreach (bool minimize in new[] {false,true})
            {
                if (minimize) center.WindowState=WindowState.Minimized;
                else chat.Visibility=Visibility.Collapsed;
                string text=minimize ? "В свёрнутом окне" : "На другой вкладке";
                for (int i=0;i<4;i++)
                {
                    await c.Send(a.Id,text+i,token);
                    await Wait(()=>a.Profile.Messages.Any(m=>m.Conversation==c.Id && m.Text==text+i && m.Unread));
                    await center.Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle,token);
                }
                Check(Find<TextBlock>(chat,t=>t.Text==text+"3")==null,
                    $"A hidden chat stores incoming messages without rebuilding bubbles (minimized={minimize})");
                if (minimize) center.WindowState=WindowState.Normal;
                else chat.Visibility=Visibility.Visible;
                await Wait(()=>Paragraph(text+"3")!=null);
                Check(input.Text==draft && Paragraph(text+"0")!=null,"Restoring the chat shows the entire burst and keeps the draft");
            }

            const string photoPath="album.jpg";
            using (var file=File.Create(photoPath))
            {
                var encoder=new JpegBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(8,8,96,96,PixelFormats.Bgr24,null,new byte[192],24)));
                encoder.Save(file);
            }
            int visits=0;
            bool watching=false;
            var stack=new StackPanel();
            var album=new ScrollViewer {Width=240,Height=138,Content=stack};
            var photos=new ChatPhotoPreviews(album,token,()=>{visits++;return watching;});
            for (int i=0;i<24;i++)
                stack.Children.Add(photos.Add(new ChatAttachment(Guid.NewGuid(),b.Id,"album.jpg",
                    new FileInfo(photoPath).Length,new string('0',64),DateTimeOffset.UtcNow,false,ChatFileState.Complete,photoPath) {Photo=true}));
            var images=stack.Children.OfType<Image>().ToArray();
            ((Grid)chat).Children.Add(album);
            center.UpdateLayout();
            await Wait(()=>visits>0);
            Check(visits==1 && images.All(image=>image.Source==null),
                "24 photo load events share one viewport pass and decode nothing while suspended");
            watching=true;
            album.ScrollChanged+=(_,_)=>photos.Refresh();
            photos.Refresh();
            await Wait(()=>images[0].Source!=null);
            Check(images[^1].Source==null,"The first visible thumbnail loads without decoding the end of the album");
            album.ScrollToBottom();
            await Wait(()=>images[^1].Source!=null && images[0].Source==null);
            Check(true,"Scrolling replaces the visible thumbnail after a batched refresh");
        }
        finally { center.Close();localChat=null; }
    }
}
