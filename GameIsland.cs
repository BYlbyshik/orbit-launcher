using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Orbit;

enum GameIslandEdge { Top, Bottom, Off }

// The game stays in the foreground. This window accepts pointer clicks only within the visible island.
sealed partial class GameIsland : Window
{
    readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
    readonly GameMotion entrance = new();
    readonly GameConsoleWindow host;
    readonly nint target;
    readonly string gameName;
    readonly GameConsoleAppearance options;
    readonly int padding;
    long deadline, confirmUntil;
    int lastMinute = -1, lastUnread = -1;
    bool closed, playerPage, busy;
    GameConsoleCall? call;
    AuraMusic? player;
    (CallButtonState? Buttons, string? Source, string? Track, bool? Playing, bool Voice)? pressed;

    internal bool WantsMusic => !closed && (call is null || playerPage);
    internal bool Monitoring => timer.IsEnabled || entrance.Running;

    // These are registered on the island's own HWND. Closing it releases the bindings even on shutdown.
    const int ChangePageKey = 1, PlaybackKey = 2, MicKey = 3;
    HwndSource? input;
    int activeKeys, wantedKeys;

    void ConfigureActions()
    {
        if (input is not { IsDisposed: false } live) return;
        Configure(ChangePageKey, Key.F5, Switch.Visibility == Visibility.Visible);
        Configure(PlaybackKey, Key.F6, WantsMusic && player is not null && Play.IsEnabled);
        Configure(MicKey, Key.F7, !WantsMusic && Mic.Visibility == Visibility.Visible);

        void Configure(int id, Key key, bool needed)
        {
            int flag = 1 << id;
            if (needed == ((wantedKeys & flag) != 0)) return;
            if (needed)
            {
                wantedKeys |= flag;
                if (Native.RegisterHotKey(live.Handle, id, 0x4003, (uint)KeyInterop.VirtualKeyFromKey(key))) activeKeys |= flag;
            }
            else
            {
                if ((activeKeys & flag) != 0) Native.UnregisterHotKey(live.Handle, id);
                activeKeys &= ~flag;
                wantedKeys &= ~flag;
            }
        }
    }

    nint IslandMessage(nint handle, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != 0x0312 || (int)wParam is < ChangePageKey or > MicKey) return 0;
        int id = (int)wParam;
        if ((activeKeys & (1 << id)) == 0) return 0;
        handled = true;
        var state = Snapshot();
        Dispatcher.BeginInvoke(() =>
        {
            if (!Current() || state != Snapshot() || (activeKeys & (1 << id)) == 0) return;
            Renew();
            var action = id == ChangePageKey ? Switch : id == MicKey ? Mic : Play;
            if (action.IsVisible && action.IsEnabled)
                action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        return 0;
    }

    void ReleaseActions()
    {
        if (input is not { IsDisposed: false } live) return;
        for (int id = ChangePageKey; id <= MicKey; id++)
            if ((activeKeys & (1 << id)) != 0) Native.UnregisterHotKey(live.Handle, id);
        activeKeys = wantedKeys = 0;
        live.RemoveHook(IslandMessage);
        input = null;
    }


    internal GameIsland(GameConsoleWindow host, nint target, string gameName, GameConsoleAppearance options,
        string? shortcut, bool motion)
    {
        this.host = host;
        this.target = target;
        this.gameName = gameName;
        this.options = options;
        InitializeComponent();
        if (!OrbitComponents.Transport) Chats.Visibility = Visibility.Collapsed;
        RefreshPalette();
        double scale = options.Scale / 100d;
        Width = 560 * scale;
        Height = 68 * scale;
        padding = 12 + options.SafeArea * 4;
        Dismiss.ToolTip = shortcut is null ? "Скрыть остров" : "Скрыть · " + shortcut;
        SourceInitialized += (_, _) =>
        {
            nint handle = new WindowInteropHelper(this).Handle;
            Native.MakeOverlayNoActivate(handle);
            input = HwndSource.FromHwnd(handle);
            input?.AddHook(IslandMessage);
            ConfigureActions();
            Position();
        };
        SizeChanged += (_, _) => { if (IsVisible) Position(); };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(Position);
        Loaded += (_, _) =>
        {
            if (closed) return;
            Position();
            if (motion) AnimateEntrance();
        };
        PreviewMouseLeftButtonDown += (_, _) =>
        {
            Choose(null);
            pressed = Snapshot();
            Renew();
        };
        PreviewMouseLeftButtonUp += (_, _) => Dispatcher.BeginInvoke(() => pressed = null);
        MouseLeave += (_, _) => Renew();
        timer.Tick += (_, _) => Tick(Environment.TickCount64);
        Closing += (_, _) => { closed = true; timer.Stop(); entrance.FinishAll(); ReleaseActions(); };
        UpdateClock();
        Renew();
    }

    void AnimateEntrance()
    {
        double from = options.IslandEdge == GameIslandEdge.Bottom ? 6 : -6;
        var shift = new TranslateTransform();
        Plate.RenderTransform = shift;
        entrance.Start(Plate, 145, left => shift.Y = from * left, quadratic: true);
    }

    internal void FinishMotion() => entrance.FinishAll();

    internal void RefreshPalette()
    {
        foreach (var key in new[] { "Editor", "Control", "Edge", "Hover", "Accent", "AccentText", "Ink", "Text", "Muted", "Focus" })
            Resources["Console" + key] = host.Resources["Console" + key];
        var glow = ((SolidColorBrush)host.Resources["ConsoleGlow"]).Color;
        Wash.Background = new LinearGradientBrush(glow, Color.FromArgb(0, glow.R, glow.G, glow.B), 6);
    }

    void Position()
    {
        if (closed) return;
        nint handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        int inset = (int)Math.Round(padding * dpi.DpiScaleY);
        if (Native.OverlayWorkWidth(target) is > 0 and var pixels)
        {
            double scale = Math.Min(options.Scale / 100d, Math.Max(.25, (pixels - 2 * inset) / (560 * dpi.DpiScaleX)));
            if (Math.Abs(Width - 560 * scale) > .01) { Width = 560 * scale; Height = 68 * scale; }
        }
        Native.PlaceOverlayAtWorkArea(handle, target, inset, bottom: options.IslandEdge == GameIslandEdge.Bottom, center: true);
    }

    internal void Present()
    {
        Show();
        if (!closed) { timer.Start(); Paint(); }
    }

    void Renew() => deadline = Environment.TickCount64 + options.IslandSeconds * 1000L;

    internal void CheckAnchor(nint foreground)
    {
        if (!closed && foreground != target) Close();
    }

    internal void Tick(long now)
    {
        if (closed) return;
        CheckAnchor(host.IslandForeground());
        if (closed) return;
        if (options.IslandSeconds > 0 && !IsMouseOver && now >= deadline) { Close(); return; }
        UpdateClock();
        if (confirmUntil != 0 && now >= confirmUntil) { confirmUntil = 0; Paint(); }
    }

    void UpdateClock()
    {
        var now = DateTime.Now;
        int minute = now.Hour * 60 + now.Minute;
        if (lastMinute == minute) return;
        lastMinute = minute;
        Clock.Text = now.ToString("HH:mm");
    }

    // Playback position and timestamps change even when no island controls need updating.
    static bool SameTrackControls(MusicTrack? a, MusicTrack? b) =>
        ReferenceEquals(a, b) || a != null && b != null && a.Title == b.Title &&
        a.Artist == b.Artist && ReferenceEquals(a.Art, b.Art) && a.Playing == b.Playing &&
        a.CanPlay == b.CanPlay && a.CanPause == b.CanPause && a.CanNext == b.CanNext && a.CanPrevious == b.CanPrevious;

    internal void UpdateState(GameConsoleCall? next, int unread, AuraMusic? music)
    {
        if (closed) return;
        if (next?.Session != call?.Session || next?.Ringing != call?.Ringing)
        {
            Choose(null);
            playerPage = false;
            confirmUntil = 0;
            Renew();
        }
        bool repaint = lastUnread < 0 || call != next || WantsMusic && !SameTrackControls(player?.Track, music?.Track);
        call = next;
        player = music;
        if (lastUnread != unread)
        {
            lastUnread = unread;
            Count.Text = unread > 99 ? "99+" : unread.ToString();
            Unread.Visibility = ShowWhen(unread > 0);
            Describe(Chats, unread > 0 ? $"Чаты · непрочитанных {unread}" : "Открыть чаты");
        }
        if (repaint) Paint();
    }

    static Visibility ShowWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    static void Describe(Button button, string name)
    {
        button.ToolTip = name;
        AutomationProperties.SetName(button, name);
    }

    void Paint()
    {
        bool voice = !WantsMusic;
        var track = player?.Track;
        Voice.Visibility = CallActions.Visibility = ShowWhen(voice);
        Switch.Visibility = ShowWhen(call is { Ringing: false });
        Switch.Content = voice ? "\uE8D6" : "\uE717";
        Describe(Switch, voice ? "Перейти к музыке" : "Вернуться к звонку");
        Playback.Visibility = ShowWhen(!voice && track is not null);
        Mark.Visibility = ShowWhen(!voice && track?.Art is null);
        var cover = voice ? null : track?.Art;
        if (cover is null) Artwork.SetResourceReference(Border.BackgroundProperty, "ConsoleHover");
        else if (!ReferenceEquals((Artwork.Background as ImageBrush)?.ImageSource, cover))
            Artwork.Background = new ImageBrush(cover) { Stretch = Stretch.UniformToFill };
        if (voice && call is { } current)
        {
            bool confirm = confirmUntil != 0;
            Headline.Text = current.Name;
            Subtitle.Text = confirm ? "Нажми ещё раз для выхода" :
                current.Direct is not null || current.Ringing || current.PlaybackPaused || !current.HasMedia ? current.Detail :
                current.Speaker is { } speaker ? "Говорит " + speaker :
                current.Muted ? "Микрофон выключен" : $"В звонке · {current.Participants}";
            LevelLeft.Height = current.Speaker is null ? 16 : 11;
            LevelMid.Height = current.Speaker is null ? 10 : 24;
            Answer.Visibility = ShowWhen(current.Ringing);
            Answer.Content = current.AnswerGlyph;
            Describe(Answer, current.AnswerHint);
            Mic.Visibility = ShowWhen(!current.Ringing && current.HasMedia);
            Expand.Visibility = ShowWhen(!current.Ringing);
            Mic.Content = current.Muted ? "\uEC54" : "\uE720";
            Mic.SetResourceReference(BackgroundProperty, current.Muted ? "ConsoleAccent" : "ConsoleHover");
            Mic.SetResourceReference(ForegroundProperty, current.Muted ? "ConsoleInk" : "ConsoleText");
            Describe(Mic, current.Muted ? "Включить микрофон" : "Выключить микрофон");
            End.Content = confirm ? "\uE73E" : "\uE137";
            Describe(End, current.Ringing ? "Отклонить" : confirm ? "Подтвердить выход" : "Завершить звонок");
        }
        else
        {
            Mark.Text = track is null ? "\uECAA" : "\uE8D6";
            Headline.Text = track?.Title ?? gameName;
            Subtitle.Text = track is null ? call is null ? "Игровой режим" : "Нет активного трека" :
                string.IsNullOrWhiteSpace(track.Artist) ? "AURA" : track.Artist;
            Previous.IsEnabled = track?.CanPrevious == true;
            Next.IsEnabled = track?.CanNext == true;
            Play.Content = track?.Playing == true ? "\uE769" : "\uE768";
            Play.IsEnabled = track is not null && (track.Playing ? track.CanPause : track.CanPlay);
            Describe(Play, track?.Playing == true ? "Пауза" : "Воспроизвести");
        }
        Headline.ToolTip = Headline.Text;
        Subtitle.ToolTip = Subtitle.Text;
        ConfigureActions();
        Hint(Switch, ChangePageKey, "F5");
        Hint(Play, PlaybackKey, "F6");
        Hint(Mic, MicKey, "F7");

        void Hint(Button control, int id, string key)
        {
            if ((activeKeys & (1 << id)) != 0) control.ToolTip = AutomationProperties.GetName(control) + " · Ctrl+Alt+" + key;
        }
    }

    (CallButtonState?, string?, string?, bool?, bool) Snapshot() =>
        (call?.Buttons, player?.Session, player?.TrackKey, player?.Track.Playing, !WantsMusic);

    // Re-check the target and session if a call arrived or a song changed between mouse down and up.
    bool Current() => !closed && !busy && target == host.IslandForeground() &&
        (pressed is null || pressed == Snapshot());

    Button? selected;
    internal ControllerTarget PadTarget =>
        selected == Play || selected == Previous || selected == Next
            ? ControllerTarget.Player(selected, player)
            : new(selected, call?.Buttons, selected == End ? confirmUntil : 0);

    void Choose(Button? next)
    {
        if (selected == next) return;
        selected?.ClearValue(Button.BorderBrushProperty);
        selected = next;
        selected?.SetResourceReference(Button.BorderBrushProperty, "ConsoleFocus");
    }

    internal bool HandlePad(int pressed)
    {
        if ((pressed & 0x2000) != 0) Close();
        else if ((pressed & 0x1000) != 0) ActivateSelection();
        else if ((pressed & 15) != 0) Navigate((pressed & 5) != 0 ? -1 : 1);
        return true;
    }

    internal bool HandleKey(Key key, bool repeat)
    {
        switch (key)
        {
            case Key.Escape: if (!repeat) Close(); return true;
            case Key.Left: Navigate(-1); return true;
            case Key.Right: Navigate(1); return true;
            case Key.Tab: Navigate(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1); return true;
            case Key.Enter:
            case Key.Space: if (!repeat) ActivateSelection(); return true;
            default: return false;
        }
    }

    void Navigate(int step)
    {
        Renew();
        Button[] actions = { Library, Switch, Answer, Mic, Expand, End, Previous, Play, Next, Chats, Dismiss };
        int index = selected is null ? step > 0 ? -1 : 0 : Array.IndexOf(actions, selected);
        for (int i = 0; i < actions.Length; i++)
        {
            index = (index + step + actions.Length) % actions.Length;
            if (!actions[index].IsVisible || !actions[index].IsEnabled) continue;
            Choose(actions[index]);
            return;
        }
    }

    void ActivateSelection()
    {
        Renew();
        if (selected is not { IsVisible: true, IsEnabled: true } button) { Navigate(1); return; }
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    void SwitchPage(object sender, RoutedEventArgs e)
    {
        if (!Current() || call is not { Ringing: false }) return;
        confirmUntil = 0;
        playerPage = !playerPage;
        if (playerPage && !host.IsConsoleForeground) player = null;
        Paint();
        host.IslandPlayerChanged();
    }

    void DismissClick(object sender, RoutedEventArgs e) => Close();

    void OpenChats(object sender, RoutedEventArgs e)
    {
        if (!Current()) return;
        Close();
        host.RevealIslandChats();
    }

    void OpenLibrary(object sender, RoutedEventArgs e)
    {
        if (!Current()) return;
        Close();
        host.Present();
    }

    void PreviousClick(object sender, RoutedEventArgs e) => ControlMusic(MusicCommand.Previous);
    void NextClick(object sender, RoutedEventArgs e) => ControlMusic(MusicCommand.Next);
    void PlayClick(object sender, RoutedEventArgs e) =>
        ControlMusic(player?.Track.Playing == true ? MusicCommand.Pause : MusicCommand.Play);

    void ControlMusic(MusicCommand command)
    {
        if (Current() && WantsMusic && player is not null) host.IslandMusic(player, command);
    }

    void AnswerClick(object sender, RoutedEventArgs e) => ControlCall(GameConsoleCallAction.Answer);
    void MicClick(object sender, RoutedEventArgs e) => ControlCall(GameConsoleCallAction.ToggleMic);
    void ExpandClick(object sender, RoutedEventArgs e) => ControlCall(GameConsoleCallAction.Open);

    void EndClick(object sender, RoutedEventArgs e)
    {
        if (!Current() || call is null || WantsMusic) return;
        long now = Environment.TickCount64;
        if (!call.Ringing && now >= confirmUntil)
        {
            confirmUntil = now + 3000;
            Paint();
            return;
        }
        ControlCall(GameConsoleCallAction.End);
    }

    async void ControlCall(GameConsoleCallAction action)
    {
        if (!Current() || call is null || WantsMusic) return;
        action = call.Route(action);
        busy = true;
        confirmUntil = 0;
        if (action == GameConsoleCallAction.Open) Close();
        try { await host.IslandCall(call.Buttons, action); }
        finally { busy = false; if (!closed) Paint(); }
    }
}
