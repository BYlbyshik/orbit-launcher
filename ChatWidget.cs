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
        var link = Button(Label("Открыть чат", 12, Accent, true), () => OpenLocalChat(widget.Source),
            Chrome(ThemeTone.Control, "#50476285"));
        link.Margin = new Thickness(0, 5, 0, 0);
        link.HorizontalAlignment = HorizontalAlignment.Left;
        row.Children.Add(link);
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
        bool checking = false;

        async void Refresh()
        {
            if (exiting || preview || fullscreen || !row.IsVisible || checking) return;
            if (localChat is not { } service || service.Profile.Contacts.FirstOrDefault(contact => contact.Id == widget.Source) is not { } contact)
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
            var contacts = service.Profile.Contacts.OrderBy(contact => contact.Name).ToArray();
            if (contacts.Length == 0) { ChatFromMenu(); return; }
            var (dialog, body) = CreateEditor("Контакт для виджета", 380);
            var choices = contacts.Select(contact => (contact.Id, contact.Name)).Prepend(("", "Все контакты"));
            var picker = new MonitorPicker<string>(choices, widget.Source);
            body.Children.Add(picker.Control);
            var done = Button(Label("Сохранить", 12, Dark, true), () => dialog.DialogResult = true, Accent);
            done.Margin = new Thickness(0, 9, 0, 0);
            done.HorizontalAlignment = HorizontalAlignment.Right;
            body.Children.Add(done);
            if (!ShowEditor(dialog, picker.Control)) return;
            widget.Source = picker.Value;
            refreshed();
        }
        catch (Exception ex) when (ChatError(ex)) { if (!exiting) Report(ex.Message); }
    }

    void PreviewVoiceOverlay(string path)
    {
        var plate = Panel(Chrome(ThemeTone.Window, "#182137"), 16,
            new Thickness(12, 9, 12, 10), Chrome(ThemeTone.Edge, "#635F84A9"));
        var content = new StackPanel();
        plate.Child = content;
        var header = new DockPanel { Margin = new Thickness(1, 0, 1, 5) };
        var muted = Glyph("\uE720", 12, Muted);
        DockPanel.SetDock(muted, Dock.Right);
        header.Children.Add(muted);
        header.Children.Add(Label("Голосовой чат", 12, Text, true));
        content.Children.Add(header);
        Add("Мира", true, false);
        Add("Ник", false, true);

        void Add(string name, bool speaking, bool micMuted)
        {
            var line = new DockPanel();
            var avatar = Panel(Chrome(speaking ? ThemeTone.Selected : ThemeTone.Inset, "#7F547298"),
                8, stroke: speaking ? Accent : null);
            avatar.Width = avatar.Height = 23;
            avatar.Margin = new Thickness(0, 0, 8, 0);
            avatar.Child = new TextBlock
            {
                Text = name[..1], FontSize = 11, Foreground = speaking ? Accent : Text,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            line.Children.Add(avatar);
            var symbol = Glyph(micMuted ? "\uE198" : "\uE720", 11, speaking ? Accent : Muted);
            symbol.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(symbol, Dock.Right);
            line.Children.Add(symbol);
            var label = Label(name, 12, Text, true);
            label.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(label);
            var row = Panel(Chrome(speaking ? ThemeTone.Selected : ThemeTone.Inset, "#46405271"),
                9, new Thickness(5, 3, 7, 3));
            row.Child = line;
            row.Margin = new Thickness(0, 2, 0, 0);
            content.Children.Add(row);
        }

        var size = new Size(224, 110);
        plate.Measure(size);
        plate.Arrange(new Rect(size));
        plate.UpdateLayout();
        SavePreview(plate, path, (int)size.Width, (int)size.Height);
    }
}
