using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Orbit;

// Shared paged picker. Only the visible cards own DWM handles.
sealed class WindowDeck : DockPanel, IDisposable
{
    internal sealed record Row(Item App, RunningWindow Window);
    readonly Window host;
    readonly bool compact;
    readonly UniformGrid cards = new();
    readonly TextBlock page, empty, status;
    readonly Button previous, next, back;
    readonly List<Button> choices = new();
    readonly List<(TextBlock Title, Button Close)> captions = new();
    readonly List<WindowThumbnail> previews = new();
    Row[] rows = Array.Empty<Row>();
    bool queued, disposed, suspended;
    int index, capacity = 1;

    internal int Index => index;
    internal int ActiveCount => previews.Count(x => x.Live);
    internal int PageSize => capacity;
    internal event Action<Row>? Picked;
    internal event Action<Row>? CloseRequested;
    internal event Action? Dismissed;

    Brush Tone(string key, Brush fallback) => host.TryFindResource("Console" + key) as Brush ?? fallback;

    TextBlock Label(string value, double size, bool subtle = false) => new()
    {
        Text = value, FontSize = size, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        FontWeight = subtle ? FontWeights.Normal : FontWeights.SemiBold,
        Foreground = subtle ? Tone("Muted", Visuals.Muted) : Tone("Text", Visuals.Text)
    };

    Button Command(string caption, string title, Action run)
    {
        var button = Visuals.Button(caption, run, padding: new Thickness(compact ? 9 : 14, compact ? 3 : 7, compact ? 9 : 14, compact ? 3 : 7));
        button.Background = Tone("Control", Visuals.Chrome(ThemeTone.Control, "#FF2D3448"));
        button.BorderBrush = Tone("Edge", Visuals.Line);
        button.Foreground = Tone("Text", Visuals.Text);
        button.Margin = new Thickness(5,0,0,0);
        button.FontSize = compact ? 14 : 16;
        button.ToolTip = title;
        AutomationProperties.SetName(button, title);
        return button;
    }

    internal WindowDeck(Window host, bool compact, string title)
    {
        this.host = host;
        this.compact = compact;
        var header = new DockPanel { Margin = new Thickness(6,0,6,compact ? 5 : 15) };
        SetDock(header, Dock.Top);
        Children.Add(header);
        back = Command(compact ? "×" : "Назад", "Скрыть список окон", () => Dismissed?.Invoke());
        previous = Command("‹", "Предыдущая страница", () => ChangePage(-1));
        next = Command("›", "Следующая страница", () => ChangePage(1));
        page = Label("", compact ? 12 : 15, true);
        page.Margin = new Thickness(4,0,4,0);
        foreach (var right in new FrameworkElement[] { back, next, page, previous })
        {
            SetDock(right, Dock.Right);
            header.Children.Add(right);
        }
        header.Children.Add(Label(title, compact ? 14 : 32));
        status = Label(compact ? "" : "Стрелки   выбор     ·     Enter / A   открыть     ·     LB / RB   страницы     ·     Esc / B   назад", 14, true);
        if (!compact)
        {
            status.Margin = new Thickness(6,12,6,0);
            SetDock(status, Dock.Bottom);
            Children.Add(status);
        }
        var body = new Grid();
        empty = Label("Ищем открытые окна…", 19, true);
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        body.Children.Add(empty);
        body.Children.Add(cards);
        Children.Add(body);
        cards.SizeChanged += (_, _) => Reflow();
        PreviewMouseWheel += (_, e) => { if (e.Delta != 0) ChangePage(-Math.Sign(e.Delta)); e.Handled = true; };
        IsVisibleChanged += (_, _) => { if (IsVisible) Schedule(); else Release(); };
        host.DpiChanged += DpiChanged;
        host.StateChanged += StateChanged;
    }

    void StateChanged(object? sender, EventArgs e)
    {
        if (host.WindowState == WindowState.Minimized) Release();
        else Schedule();
    }

    void DpiChanged(object sender, DpiChangedEventArgs e) => Schedule();

    internal void SetRows(IEnumerable<RunningApp> groups)
    {
        if (disposed) return;
        var updated = groups.SelectMany(app => app.Windows.Where(w => !w.InBackground)
            .Select(w => new Row(app.Item, w))).ToArray();
        empty.Text = "Нет открытых окон";
        if (updated.SequenceEqual(rows)) { Schedule(); return; }
        // A player or a browser can change its title frequently. Keep its live surface and focus.
        if (updated.Length == rows.Length && updated.Zip(rows).All(pair =>
            pair.First.App == pair.Second.App && SameTarget(pair.First.Window, pair.Second.Window)))
        {
            rows = updated;
            int start = index / capacity * capacity;
            for (int i = 0; i < captions.Count; i++)
            {
                var name = rows[start + i].Window.Title;
                var (label, close) = captions[i];
                if (label.Text == name) continue;
                label.Text = name;
                AutomationProperties.SetName(choices[i], name);
                string hint = $"Закрыть окно «{name}»";
                close.ToolTip = hint;
                AutomationProperties.SetName(close, hint);
            }
            Schedule();
            return;
        }
        var selected = rows.ElementAtOrDefault(index)?.Window;
        rows = updated;
        int found = selected is null ? -1 : Array.FindIndex(rows, row => SameTarget(row.Window, selected));
        index = found < 0 ? Math.Clamp(index, 0, Math.Max(0, rows.Length - 1)) : found;
        Reflow(true);
    }

    static bool SameTarget(RunningWindow a, RunningWindow b) => a.Handle == b.Handle &&
        a.OwnerProcessId == b.OwnerProcessId && a.AppProcessId == b.AppProcessId && a.ProcessStarted == b.ProcessStarted;

    void Reflow(bool force = false)
    {
        if (disposed) return;
        int columns = compact ? Math.Clamp((int)(cards.ActualWidth / 195), 1, 4)
            : Math.Clamp((int)(cards.ActualWidth / 375), 2, 4);
        int lines = compact || cards.ActualHeight < 405 ? 1 : 2;
        if (!compact && lines > 1 && rows.Length is 3 or 4) columns = 2;
        columns = Math.Min(columns, Math.Max(1, rows.Length));
        lines = Math.Min(lines, Math.Max(1, (rows.Length + columns - 1) / columns));
        if (!force && cards.Columns == columns && cards.Rows == lines) { Schedule(); return; }
        cards.Columns = columns;
        cards.Rows = lines;
        capacity = columns * lines;
        RenderPage();
    }

    void RenderPage()
    {
        bool focus = !compact && (IsKeyboardFocusWithin || !host.IsKeyboardFocusWithin);
        Release();
        previews.Clear();
        choices.Clear();
        captions.Clear();
        cards.Children.Clear();
        int start = index / capacity * capacity;
        int count = Math.Min(rows.Length - start, capacity);
        int pages = (rows.Length + capacity - 1) / capacity;
        previous.Visibility = next.Visibility = page.Visibility = pages > 1 ? Visibility.Visible : Visibility.Collapsed;
        page.Text = $"{index / capacity + 1} / {pages}";
        empty.Visibility = count > 0 ? Visibility.Collapsed : Visibility.Visible;
        for (int i = 0; i < count; i++) AddCard(start + i);
        UpdateHighlight();
        if (focus && host.IsActive) FocusCurrent();
        Schedule();
    }

    void AddCard(int position)
    {
        Row row = rows[position];
        var card = new Grid { Margin = new Thickness(compact ? 4 : 9) };
        var body = new DockPanel();
        var caption = Label(row.Window.Title, compact ? 13 : 17);
        caption.Margin = new Thickness(4,0,compact ? 30 : 43,compact ? 7 : 10);
        caption.Height = compact ? 24 : 32;
        SetDock(caption, Dock.Top);
        body.Children.Add(caption);
        if (!compact)
        {
            var name = Label(row.App.Name, 14, true);
            name.Margin = new Thickness(4,9,0,2);
            SetDock(name, Dock.Bottom);
            body.Children.Add(name);
        }
        var matte = Visuals.Panel(Tone("Back", Visuals.Chrome(ThemeTone.Inset, "#FF101523")), 10, new Thickness(7));
        var fallback = Label(row.App.Name, compact ? 13 : 20, true);
        fallback.HorizontalAlignment = HorizontalAlignment.Center;
        var frame = new Border { Child = fallback };
        frame.SizeChanged += (_, _) => Schedule();
        matte.Child = frame;
        body.Children.Add(matte);
        previews.Add(new WindowThumbnail(frame, row.Window));
        var pick = Visuals.Button(body, () =>
        {
            if (!disposed && position < rows.Length && SameTarget(rows[position].Window, row.Window)) Picked?.Invoke(rows[position]);
        }, padding: new Thickness(compact ? 7 : 13));
        pick.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        pick.VerticalContentAlignment = VerticalAlignment.Stretch;
        pick.Background = Tone("Panel", Visuals.Chrome(ThemeTone.Surface, "#FF1B2131"));
        pick.BorderThickness = new Thickness(2);
        AutomationProperties.SetName(pick, row.Window.Title);
        pick.GotKeyboardFocus += (_, _) => { index = position; UpdateHighlight(); };
        pick.MouseEnter += (_, _) => { index = position; UpdateHighlight(); };
        choices.Add(pick);
        card.Children.Add(pick);
        var close = Command("×", "Закрыть окно «" + row.Window.Title + "»", () =>
        {
            if (!disposed && position < rows.Length && SameTarget(rows[position].Window, row.Window)) CloseRequested?.Invoke(rows[position]);
        });
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.VerticalAlignment = VerticalAlignment.Top;
        close.Margin = new Thickness(0, compact ? 8 : 13, compact ? 8 : 14,0);
        close.Width = close.Height = compact ? 25 : 33;
        close.Padding = new Thickness(0);
        close.FontSize = compact ? 16 : 20;
        captions.Add((caption, close));
        card.Children.Add(close);
        cards.Children.Add(card);
    }

    void UpdateHighlight()
    {
        for (int i = 0; i < choices.Count; ++i)
            choices[i].BorderBrush = i == index % capacity ? Tone("Accent", OrbitPalette.Accent) : Tone("Edge", Visuals.Line);
    }

    internal void Feedback(string text) => status.Text = text;

    internal void FocusCurrent()
    {
        if (choices.Count == 0) back.Focus();
        else choices[index % capacity].Focus();
    }

    void ChangePage(int step)
    {
        int pages = (rows.Length + capacity - 1) / capacity;
        if (pages <= 1) return;
        Select((index / capacity + step + pages) % pages * capacity);
    }

    void Select(int position)
    {
        if (rows.Length == 0) return;
        int old = index;
        index = Math.Clamp(position, 0, rows.Length - 1);
        if (index / capacity != old / capacity) RenderPage();
        else UpdateHighlight();
        if (!compact && host.IsActive) FocusCurrent();
    }

    internal void HandlePad(int pressed)
    {
        if ((pressed & 0x0100) != 0) ChangePage(-1);
        else if ((pressed & 0x0200) != 0) ChangePage(1);
        else if ((pressed & 0x1000) != 0)
        {
            if (index < rows.Length) Picked?.Invoke(rows[index]);
            else Dismissed?.Invoke();
        }
        else if ((pressed & 15) != 0) HandleKey((pressed & 15) switch
            { 1 => Key.Up, 2 => Key.Down, 4 => Key.Left, 8 => Key.Right, _ => Key.None });
    }

    internal bool HandleKey(Key key)
    {
        switch (key)
        {
            case Key.Left: Select(index - 1); break;
            case Key.Right: Select(index + 1); break;
            case Key.Up: Select(index - cards.Columns); break;
            case Key.Down: Select(index + cards.Columns); break;
            case Key.PageUp: ChangePage(-1); break;
            case Key.PageDown: ChangePage(1); break;
            case Key.Enter:
                if (Keyboard.FocusedElement is Button button && IsAncestorOf(button) && !choices.Contains(button))
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else if (index < rows.Length) Picked?.Invoke(rows[index]);
                else Dismissed?.Invoke();
                break;
            default: return false;
        }
        return true;
    }

    internal void Suspend(bool pause)
    {
        suspended = pause;
        if (pause) Release();
        else Schedule();
    }

    void Schedule()
    {
        if (disposed || queued || suspended) return;
        queued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            queued = false;
            if (disposed || suspended || !IsVisible) return;
            foreach (var preview in previews) preview.Update(host);
        }));
    }

    void Release()
    {
        foreach (var preview in previews) preview.Dispose();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        host.DpiChanged -= DpiChanged;
        host.StateChanged -= StateChanged;
        Release();
        cards.Children.Clear();
        previews.Clear();
        choices.Clear();
        captions.Clear();
        rows = Array.Empty<Row>();
    }
}
