using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using static Orbit.Visuals;

namespace Orbit;

sealed class ChatThreadSearch
{
    readonly Func<ChatProfile> profile;
    readonly Func<string?> active;
    readonly Action<string, ChatDirectory.Hit?> select;
    readonly CancellationToken token;
    readonly TextBox field;
    readonly TextBlock count = Label("", 12, Muted);
    readonly Button older, newer;
    CancellationTokenSource? pending;
    string? conversation;
    ChatDirectory.Hit[] hits = [];
    int current;

    internal Border View { get; }
    internal bool Visible => View.Visibility == Visibility.Visible;

    internal ChatThreadSearch(Func<ChatProfile> profile, Func<string?> active,
        Action<string, ChatDirectory.Hit?> select, CancellationToken token)
    {
        this.profile = profile;
        this.active = active;
        this.select = select;
        this.token = token;

        var icon = Glyph("\uE721", 15, Muted);
        icon.Margin = new Thickness(0, 0, 9, 0);
        count.Margin = new Thickness(5, 0, 6, 0);
        count.VerticalAlignment = VerticalAlignment.Center;
        count.Name = "ChatThreadSearchCount";
        older = MessengerDesign.ActionButton("\uE70E", "Раньше · Enter", () => Move(1), 30);
        newer = MessengerDesign.ActionButton("\uE70D", "Позже · Shift+Enter", () => Move(-1), 30);
        var close = MessengerDesign.ActionButton("\uE711", "Закрыть поиск · Esc", () => Close(), 30);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Children = { count, older, newer, close } };
        View = Input(out field, "Поиск в чате", OrbitPalette.Accent, "", icon, actions);
        View.Padding = new Thickness(12, 0, 4, 0);
        View.Margin = new Thickness(12, 6, 12, 4);
        View.Height = 40;
        View.CornerRadius = new CornerRadius(13);
        View.Visibility = Visibility.Collapsed;
        field.Name = "ChatThreadSearch";
        field.MaxLength = 100;
        field.FontSize = 14;
        AutomationProperties.SetName(field, "Поиск в чате");
        field.ToolTip = "Текст сообщений, имена файлов и подписи";
        field.TextChanged += (_, _) => Search();
        View.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            else if (!field.IsKeyboardFocused) return;
            else if (e.Key == Key.Enter) Move(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
            else if (e.Key is Key.Up or Key.Down) Move(e.Key == Key.Up ? 1 : -1);
            else return;
            e.Handled = true;
        };
        Reset();
    }

    internal void Open()
    {
        if (token.IsCancellationRequested || active() is not { } id) return;
        if (conversation != id) Close(false);
        conversation = id;
        View.Visibility = Visibility.Visible;
        field.Focus();
        field.SelectAll();
    }

    internal void Close(bool clearSelection = true)
    {
        if (!Visible) return;
        var id = conversation;
        conversation = null;
        View.Visibility = Visibility.Collapsed;
        Reset();
        field.Clear();
        if (clearSelection && id != null && id == active() && !token.IsCancellationRequested)
            select(id, null);
    }

    void Reset()
    {
        pending?.Cancel();
        pending = null;
        current = 0;
        hits = [];
        count.Text = "";
        older.IsEnabled = newer.IsEnabled = false;
    }

    async void Search()
    {
        if (conversation is not { } id || id != active() || token.IsCancellationRequested) return;
        Reset();
        string query = field.Text.Trim();
        if (query.Length == 0) { ShowHit(null); return; }
        count.Text = "…";
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        pending = request;
        try
        {
            await Task.Delay(150, request.Token);
            var snapshot = profile();
            var result = await Task.Run(() => Lookup(snapshot, id, query, request.Token), request.Token);
            if (pending != request || request.IsCancellationRequested || conversation != id || id != active()) return;
            hits = result;
            older.IsEnabled = newer.IsEnabled = hits.Length > 1;
            if (hits.Length == 0)
            {
                count.Text = "Не найдено";
                ShowHit(null);
            }
            else Move(0);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (pending == request) pending = null; }
    }

    void Move(int step)
    {
        if (hits.Length == 0) return;
        current = (current + step + hits.Length) % hits.Length;
        count.Text = $"{current + 1} из {hits.Length}";
        ShowHit(hits[current]);
    }

    void ShowHit(ChatDirectory.Hit? hit)
    {
        if (conversation is not { } id || id != active() || token.IsCancellationRequested) return;
        bool focusSearch = View.IsKeyboardFocusWithin;
        select(id, hit);
        if (focusSearch && conversation == id && Visible) field.Focus();
    }

    static ChatDirectory.Hit[] Lookup(ChatProfile snapshot, string id, string query, CancellationToken token)
    {
        var found = new List<ChatDirectory.Hit>();
        bool Matches(string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        foreach (var message in snapshot.Messages)
        {
            token.ThrowIfCancellationRequested();
            if (message.Conversation == id && Matches(message.Text))
                found.Add(new(message.Id, false, message.Stamp, message.Text, Query: query));
        }
        foreach (var file in snapshot.Attachments)
        {
            token.ThrowIfCancellationRequested();
            if (file.Conversation != id) continue;
            string label = file.Photo ? "Фото" : file.Voice ? "Голосовое сообщение" : file.Name;
            if (Matches(label) || Matches(file.Name) || Matches(file.Caption))
                found.Add(new(file.BatchId ?? file.Id, true, file.Stamp, label));
        }
        // A batch is one visible bubble. Keep the newest matching attachment in it.
        return found.OrderByDescending(hit => hit.Stamp).DistinctBy(hit => (hit.File, hit.Id)).ToArray();
    }
}
