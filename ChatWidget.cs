using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    FrameworkElement ChatWidget(MenuWidget widget)
    {
        var row = new StackPanel();
        var status = Label("Открыть список контактов", 11.5, Muted);
        status.TextTrimming = TextTrimming.CharacterEllipsis;
        row.Children.Add(status);
        bool quickCall = widget.ChatQuickCall && widget.Source.Length > 0;
        var link = Button(Label(quickCall ? "Позвонить" : "Открыть чат", 12, Accent, true), () =>
        {
            if (quickCall) CallContact(widget.Source);
            else OpenLocalChat(widget.Source);
        }, Chrome(ThemeTone.Control, "#50476285"));
        link.Margin = new Thickness(0, 5, 0, 0);
        link.HorizontalAlignment = HorizontalAlignment.Left;
        row.Children.Add(link);
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
        bool checking = false;

        async void Refresh()
        {
            if (exiting || preview || fullscreen || !row.IsVisible || checking) return;
            if (localChat is not { } service) return;
            if (service.Profile.Groups.FirstOrDefault(group => group.Conversation == widget.Source &&
                group.State == ChatGroupState.Joined) is { } group)
            {
                var peers = group.Members.Where(member => member != service.Id).ToArray();
                string Caption() => group.Name + " · " + peers.Count(service.Online) + " на связи";
                status.Text = Caption();
                if (service.Listening)
                {
                    checking = true;
                    try
                    {
                        await System.Threading.Tasks.Task.WhenAll(peers.Where(member => !service.Online(member))
                            .Select(member => service.Ping(member, System.Threading.CancellationToken.None)));
                        status.Text = Caption();
                    }
                    finally { checking = false; }
                }
                return;
            }
            if (service.Profile.Contacts.FirstOrDefault(contact => contact.Id == widget.Source) is not { } contact)
                return;
            status.Text = contact.Name + (service.Online(contact.Id) ? " · на связи" : " · связь не подтверждена");
            if (!service.Listening) return;
            checking = true;
            try
            {
                bool reachable = await service.Ping(contact.Id, System.Threading.CancellationToken.None);
                status.Text = contact.Name + (reachable ? " · на связи" : " · связь не подтверждена");
            }
            finally { checking = false; }
        }

        void VisibilityChanged()
        {
            if (row.IsVisible && row.IsLoaded && !preview && widget.Source.Length > 0) { timer.Start(); Refresh(); }
            else timer.Stop();
        }
        row.Loaded += (_, _) => VisibilityChanged();
        row.Unloaded += (_, _) => timer.Stop();
        row.IsVisibleChanged += (_, _) => VisibilityChanged();
        timer.Tick += (_, _) => Refresh();
        return row;
    }

    async void ChooseChatContact(MenuWidget widget, Action refreshed)
    {
        try
        {
            var service = await GetLocalChat();
            var profile = service.Profile;
            var conversations = profile.Contacts.Select(contact => (Id: contact.Id, Name: contact.Name))
                .Concat(profile.Groups.Where(group => group.State == ChatGroupState.Joined)
                    .Select(group => (Id: group.Conversation, Name: "Группа · " + group.Name)))
                .OrderBy(item => item.Name).ToArray();
            if (conversations.Length == 0) { ChatFromMenu(); return; }
            var (dialog, body) = CreateEditor("Виджет чата", 380);
            var choices = conversations.Prepend(("", "Все чаты"));
            var picker = new MonitorPicker<string>(choices, widget.Source);
            body.Children.Add(picker.Control);
            var quickCall = new CheckBox
            {
                Content = "Звонок по нажатию", IsChecked = widget.ChatQuickCall,
                Foreground = Text, Margin = new Thickness(0, 10, 0, 0)
            };
            body.Children.Add(quickCall);
            var done = Button(Label("Сохранить", 12, Dark, true), () => dialog.DialogResult = true, Accent);
            done.Margin = new Thickness(0, 9, 0, 0);
            done.HorizontalAlignment = HorizontalAlignment.Right;
            body.Children.Add(done);
            if (!ShowEditor(dialog, picker.Control)) return;
            widget.Source = picker.Value;
            widget.ChatQuickCall = quickCall.IsChecked == true;
            refreshed();
        }
        catch (Exception ex) when (ChatError(ex)) { if (!exiting) Report(ex.Message); }
    }

    void PreviewVoiceOverlay(string path)
    {
        var plate = LocalCallOverlay.Preview(new CallOverlayRow("Мира", false, true), new CallOverlayRow("Ник", true, false));
        var size = new Size(224, 112);
        plate.Measure(size);
        plate.Arrange(new Rect(size));
        plate.UpdateLayout();
        SavePreview(plate, path, (int)size.Width, (int)size.Height);
    }
}
