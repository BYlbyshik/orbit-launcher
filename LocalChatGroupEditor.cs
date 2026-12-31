using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    (string Name, string[] Members)? ChooseNewChatGroup(LocalMessenger service, ChatContact[] contacts)
    {
        if (contacts.Length < 2) throw new InvalidOperationException("Добавьте хотя бы два контакта для группы.");
        var (dialog, body) = CreateEditor("Новая группа", 420);
        var field = Input(out var name, "Название группы", Accent, "");
        name.MaxLength = 48;
        body.Children.Add(field);
        var caption = Label($"Участники · от 2 до {LocalMessenger.GroupMemberLimit - 1}", 12, Muted, true);
        caption.Margin = new Thickness(3, 14, 0, 0);
        body.Children.Add(caption);
        var hint = Label("VPN не нужен. Для общего звонка каждый должен быть на связи с остальными через Orbit или LAN.",12,Muted);
        hint.TextWrapping=TextWrapping.Wrap;
        hint.Margin=new Thickness(3,5,4,0);
        body.Children.Add(hint);
        var rows = new StackPanel();
        var viewport = new ScrollViewer
        {
            Content = rows, MaxHeight = 222, Margin = new Thickness(0, 8, 0, 12),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        viewport.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        body.Children.Add(viewport);
        var selection = new HashSet<string>();
        var confirm = Button(Label("Создать и пригласить", 12, Dark, true), () => dialog.DialogResult = true, Accent);
        confirm.HorizontalAlignment = HorizontalAlignment.Right;
        confirm.IsDefault = true;
        void Update() => confirm.IsEnabled = selection.Count is >= 2 and < LocalMessenger.GroupMemberLimit &&
            !string.IsNullOrWhiteSpace(name.Text);
        foreach (var contact in contacts.OrderByDescending(c => service.Online(c.Id)).ThenBy(contact => contact.DisplayName))
        {
            var line = new DockPanel { Margin = new Thickness(9, 0, 0, 0) };
            bool online = service.Online(contact.Id);
            line.Children.Add(LocalChatAppearance.Avatar(contact.DisplayName, false, online, 32, "lan:" + contact.Id,
                ChatAvatars.LinkedKey(service.Profile, contact.Id, null)));
            var title = Label(contact.DisplayName, 13.5, Text, true);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            var route = Label(online ? service.ChatPath(contact.Id) : "Не в сети",11,online ? Accent : Muted);
            line.Children.Add(new StackPanel { Children = { title, route } });
            var check = new CheckBox { Content = line, Margin = new Thickness(2),
                VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            System.Windows.Automation.AutomationProperties.SetName(check, contact.DisplayName);
            check.Checked += (_, _) => { selection.Add(contact.Id); Update(); };
            check.Unchecked += (_, _) => { selection.Remove(contact.Id); Update(); };
            var plate = Panel(Chrome(ThemeTone.Inset, "#7D1B2740"), 14, new Thickness(10, 4, 8, 4));
            plate.Margin = new Thickness(0, 0, 5, 4);
            plate.Child = check;
            rows.Children.Add(plate);
        }
        name.TextChanged += (_, _) => Update();
        body.Children.Add(confirm);
        Update();
        return ShowEditor(dialog, name) ? (name.Text.Trim(), selection.ToArray()) : null;
    }
}
