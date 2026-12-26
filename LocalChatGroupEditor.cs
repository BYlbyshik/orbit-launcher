using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    (string Name, string[] Members)? ChooseNewChatGroup(ChatContact[] contacts)
    {
        if (contacts.Length < 2) throw new InvalidOperationException("Добавьте хотя бы два контакта для группы.");
        var (dialog, body) = CreateEditor("Новая группа", 420);
        var field = Input(out var name, "Название группы", Accent, "");
        name.MaxLength = 48;
        body.Children.Add(field);
        var rows = new StackPanel();
        var viewport = new ScrollViewer
        {
            Content = rows, MaxHeight = 245, Margin = new Thickness(0, 9, 0, 7),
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
        foreach (var contact in contacts.OrderBy(contact => contact.DisplayName))
        {
            var check = new CheckBox { Content = Label(contact.DisplayName, 13, Text), Margin = new Thickness(4) };
            check.Checked += (_, _) => { selection.Add(contact.Id); Update(); };
            check.Unchecked += (_, _) => { selection.Remove(contact.Id); Update(); };
            rows.Children.Add(check);
        }
        name.TextChanged += (_, _) => Update();
        body.Children.Add(confirm);
        Update();
        return ShowEditor(dialog, name) ? (name.Text.Trim(), selection.ToArray()) : null;
    }
}
